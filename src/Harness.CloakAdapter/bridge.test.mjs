import test from 'node:test'
import assert from 'node:assert/strict'
import { spawn } from 'node:child_process'
import { EventEmitter, once } from 'node:events'
import { Writable } from 'node:stream'
import { existsSync, readFileSync } from 'node:fs'
import { mkdtemp, readFile, rm } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { ChannelType, Client, CloakActionError, CloakRestError, CloakSendTimeoutError, CommandRegistry, Op } from '@cloak-software/bot-sdk'
import { selectThreadRecoveryMessages } from './thread-recovery.mjs'
import { createVoiceFrameReceiver } from './voice-receiver.mjs'
import {
  classifySendError,
  executeSend,
  executeTyping,
  downloadAttachmentBytes,
  validateSendReceipt,
  activityCounterReactionCleanupIds,
  activityMessageCacheEntry,
  activityReactionCleanupIds,
  activityReactions,
  activityHistoryOptions,
  channelEnvelope,
  canSendServerCard,
  controlEnvelope,
  createActivityReactionState,
  cloakAttachmentKind,
  cloakCardProjection,
  compactForumRecoveryState,
  recoverForumTarget,
  consumeVoiceFrames,
  createBindingRuntime,
  createForumPollingRuntime,
  createOutboundEmitter,
  createVoiceRuntime,
  attachmentMessageContent,
  BoundedLineDecoder,
  fatalEnvelope,
  fetchForumRecoveryPosts,
  fetchQuestionCard,
  recoverQuestionCardWithCache,
  createBoundedSerialQueue,
  createOwnedFfmpegResource,
  enqueueVoiceStatus,
  fetchActivityMessages,
  questionCardRetired,
  retireQuestionCard,
  retiredQuestionCard,
  validQuestionRetireCommand,
  findForumPost,
  findThread,
  inspectBindingThreads,
  historyCursor,
  historyRecoveryBatch,
  forumPostActivityAt,
  forumStarterMessage,
  groupSendOptions,
  inboundAttachments,
  inboundEnvelope, INBOUND_CONTENT_CUT_NOTE, REJECTED_COMMAND, rejectionEnvelope,
  inboundMentions,
  inspectBindingScope,
  interactionInboundEnvelope,
  nativeSendProjection,
  isRegisteredControlText,
  matchesActivityMessage,
  messageMutationEnvelope,
  parseStartup,
  parseDirectControl,
  parseRecoveredServerControl,
  nativeCommandTable,
  commandMessageText,
  commandEnvelope,
  registerNativeCommands,
  permissionsEnvelope,
  PcmUtteranceSegmenter,
  PcmBufferBudget,
  MAX_AGGREGATE_PCM_BYTES,
  pcm16Wave,
  publishRuntimePresence,
  prepareVoiceStatus,
  questionInteractionAllowed,
  questionSelectionContent,
  questionTextContent,
  readyEnvelope,
  reconcileActivityReactions,
  reconcileForumTargets,
  recoverDisconnectWindow,
  REQUIRED_PERMISSIONS,
  resolveActivityReactionIds,
  resolveSubconversationKind,
  resolveThreadParent,
  releaseVoiceMediaAfterDisconnect,
  refreshBindingAfterTopology,
  refreshAllowedVoiceSubscriptions,
  restoreVoiceMediaAfterRejoin,
  observeVoiceRoomLoss,
  resumeBindingAfterReconnect,
  reusableActivityMessage,
  safeCorrelationId,
  sameActivityMessageIdentity,
  selectActivityHistoryMessage,
  selectDisconnectRecoveryMessages,
  serializeOutboundLine,
  splitForSend,
  shouldStopAfterStartupFailure,
  terminalDisconnectEnvelope,
  topologyEnvelope,
  validateAttachmentCommand,
  validateSendCommand,
  validateChannelResolveCommand,
  validateBindingTargetsCommand,
  validateForumTargetsCommand,
  validateVoiceConfigurationCommand,
  validateActivityCommand,
  validateTypingCommand,
  validateVoiceCommand,
  validateMusicToolCommand,
  musicRoomRefusal,
  musicState,
  musicCandidates,
  validateVoicePlaybackTarget,
  voiceSessionEnvelope,
  voiceFollowTargetPresent,
  VoicePlaybackInterlock,
  stopVoiceOutput,
  enqueueVoiceMedia,
  voiceUtteranceEnvelope,
  configureOutboundAttachmentLimits,
  configureInboundAttachmentLimit,
  attachmentFailureEnvelope,
  downloadAttachmentToSpool,
  leaveVoiceSession,
  leaveExpectedVoiceRoom,
  voiceCommandChangesRoom,
  withSkippedAttachmentNote,
} from './bridge.mjs'

// Core's CloakOutboundAttachmentLimits, as the bridge receives them at startup.
const OUTBOUND_ATTACHMENT_LIMITS = Object.freeze({
  maxFiles: 8, maxFileBytes: 10 * 1024 * 1024, maxTotalBytes: 25 * 1024 * 1024 })
configureOutboundAttachmentLimits(OUTBOUND_ATTACHMENT_LIMITS)
// Core's AttachmentLimits.MaxFileBytes, the inbound per-file limit the bridge receives at startup.
const INBOUND_ATTACHMENT_MAX_BYTES = 25 * 1024 * 1024
configureInboundAttachmentLimit(INBOUND_ATTACHMENT_MAX_BYTES)

test('custom question responses accept text and reject SDK dropdown arrays', () => {
  assert.equal(questionTextContent({ answer: '  A complete answer.  ' }), 'A complete answer.')
  assert.equal(questionTextContent({ answer: 'x'.repeat(4000) }), 'x'.repeat(4000))
  for (const fields of [undefined, null, {}, { answer: [] }, { answer: ['one'] },
    { answer: {} }, { answer: 42 }, { answer: true }, { answer: '' },
    { answer: '   ' }, { answer: 'x'.repeat(4001) }]) {
    assert.throws(() => questionTextContent(fields), /Invalid custom question response/)
  }
})

const ACTIVITY_REACTION_GLYPHS = [
  '👀', '🧠', '🛠️', '🗜️', '✍️', '⏳',
  '1️⃣', '2️⃣', '3️⃣', '4️⃣', '5️⃣', '6️⃣', '7️⃣', '8️⃣', '9️⃣', '➕',
]

function activityEmojiCatalog({ stripVariationSelectors = false } = {}) {
  return {
    emojis: ACTIVITY_REACTION_GLYPHS.map((character, index) => ({
      character: stripVariationSelectors ? character.replaceAll('\uFE0F', '') : character,
      id: 100 + index,
    })),
    category: [],
  }
}

function fakeTimers() {
  const timers = []
  const setTimer = (operation, delay) => {
    const timer = { operation, delay, cancelled: false, unref() {} }
    timers.push(timer)
    return timer
  }
  const clearTimer = (timer) => { timer.cancelled = true }
  const active = () => timers.filter((timer) => !timer.cancelled)
  const fire = (timer = active()[0]) => {
    assert.ok(timer, 'expected an active timer')
    timer.cancelled = true
    timer.operation()
  }
  return { timers, setTimer, clearTimer, active, fire }
}

test('bridge input decoder bounds incomplete lines before buffering the next chunk', () => {
  const decoder = new BoundedLineDecoder(5)
  assert.deepEqual(decoder.push(Buffer.from('ab')), [])
  assert.deepEqual(decoder.push(Buffer.from('c\r\ndef\n')), ['abc', 'def'])
  assert.deepEqual(decoder.push(Buffer.from('tail')), [])
  assert.deepEqual(decoder.finish(), ['tail'])
  assert.deepEqual(decoder.finish(), [])

  const boundary = new BoundedLineDecoder(3)
  assert.deepEqual(boundary.push(Buffer.from('abc\r')), [])
  assert.deepEqual(boundary.finish(), ['abc'])
  assert.deepEqual(new BoundedLineDecoder(3).push(Buffer.from('abc\r\n')), ['abc'])
  assert.throws(() => new BoundedLineDecoder(3).push(Buffer.from('abcd')),
    /size limit/)
  assert.throws(() => new BoundedLineDecoder(3).push(Buffer.from('abc\rX')),
    /size limit/)
  assert.throws(() => new BoundedLineDecoder(3).push(Buffer.from([0xff, 0x0a])),
    /not valid UTF-8/)
  const invalidEof = new BoundedLineDecoder(3)
  assert.deepEqual(invalidEof.push(Buffer.from([0xff])), [])
  assert.throws(() => invalidEof.finish(), /not valid UTF-8/)
  assert.throws(() => new BoundedLineDecoder(0), /line limit/)

  const tinyChunkCount = 1_000_000
  const tinyChunks = new BoundedLineDecoder(tinyChunkCount)
  const oneByte = Buffer.from('x')
  for (let index = 0; index < tinyChunkCount; index++)
    if (tinyChunks.push(oneByte).length !== 0) throw new Error('line completed early')
  assert.equal(tinyChunks.retainedChunkCount, 1)
  assert.deepEqual(tinyChunks.push(Buffer.from('\n')), ['x'.repeat(tinyChunkCount)])
  assert.equal(tinyChunks.retainedChunkCount, 0)

  const manyLines = new BoundedLineDecoder(10)
  let delivered = 0
  manyLines.push(Buffer.from('{}\n'.repeat(2_048)), (line) => {
    if (line !== '{}') throw new Error('line changed during incremental delivery')
    delivered++
    return true
  })
  assert.equal(delivered, 2_048)

  const consumerFailure = new BoundedLineDecoder(10)
  assert.throws(() => consumerFailure.push(Buffer.from('one\ntwo\n'), () => {
    throw new Error('consumer failed')
  }), /consumer failed/)
  assert.deepEqual(consumerFailure.push(Buffer.from('three\n')), ['three'])
})

test('Cloak attachment kinds use a conservative safe fallback', () => {
  assert.equal(cloakAttachmentKind('photo.webp'), 'image')
  assert.equal(cloakAttachmentKind('movie.MP4'), 'video')
  assert.equal(cloakAttachmentKind('voice.opus'), 'audio')
  assert.equal(cloakAttachmentKind('active.svg'), 'file')
  assert.equal(cloakAttachmentKind('notes'), 'file')
})

test('startup validates every Cloak service endpoint and keeps self-hosted REST explicit', () => {
  const base = { mode: 'runtime', token: 'a.b.secret',
    keystorePath: '/state/keys.json', mediaRoot: '/tmp/media', commands: [], outboundAttachmentLimits: OUTBOUND_ATTACHMENT_LIMITS,
    inboundAttachmentMaxBytes: INBOUND_ATTACHMENT_MAX_BYTES }
  assert.throws(() => parseStartup({ mode: 'runtime', token: 'not-a-token',
    keystorePath: '/state/keys.json', mediaRoot: '/tmp/media', commands: [], outboundAttachmentLimits: OUTBOUND_ATTACHMENT_LIMITS,
    inboundAttachmentMaxBytes: INBOUND_ATTACHMENT_MAX_BYTES }), /Invalid Cloak bridge startup/)
  assert.throws(() => parseStartup({ mode: 'runtime', token: 'a..secret',
    keystorePath: '/state/keys.json', mediaRoot: '/tmp/media', commands: [], outboundAttachmentLimits: OUTBOUND_ATTACHMENT_LIMITS,
    inboundAttachmentMaxBytes: INBOUND_ATTACHMENT_MAX_BYTES }), /Invalid Cloak bridge startup/)
  assert.equal(parseStartup({ ...base, gatewayUrl: null }).gatewayUrl, undefined)
  assert.throws(() => parseStartup({ ...base,
    gatewayUrl: 'wss://cloak.local:2001' }), /requires its explicit REST URL/)
  assert.throws(() => parseStartup({ ...base,
    gatewayUrl: 'ws://cloak.local:2001', restUrl: 'https://cloak.local' }),
  /Invalid or insecure Cloak gateway/)
  const selfHosted = parseStartup({ ...base,
    gatewayUrl: 'ws://cloak.local:2001', restUrl: 'http://127.0.0.1:3000',
    livekitUrl: 'ws://cloak.local:7880', allowInsecure: true })
  assert.equal(selfHosted.gatewayUrl, 'ws://cloak.local:2001')
  assert.equal(selfHosted.restUrl, 'http://127.0.0.1:3000')
  assert.equal(selfHosted.livekitUrl, 'ws://cloak.local:7880')
  assert.throws(() => parseStartup({ ...base,
    restUrl: 'http://cloak.local:3000', allowInsecure: true }),
  /Invalid or insecure Cloak REST/)
  assert.throws(() => parseStartup({ ...base,
    restUrl: 'https://cloak.local:3000?credential=bad' }),
  /Invalid or insecure Cloak REST/)
  assert.throws(() => parseStartup({ ...base,
    livekitUrl: 'wss://user:secret@cloak.local:7880' }), /Invalid or insecure Cloak LiveKit/)
})

test('permission manifest covers every enabled Cloak capability', () => {
  assert.deepEqual([...REQUIRED_PERMISSIONS], [
    'view_text', 'message_send', 'embed_link', 'upload_file', 'send_in_thread', 'reaction_add',
    'message_read_history', 'commands', 'voice_connect', 'voice_listen', 'voice_speak',
  ])
})

test('runtime presence publishes online once and verification stays read-only', async () => {
  const statuses = []
  const activeClient = {
    setStatus: async (status) => statuses.push(status),
  }

  await publishRuntimePresence(activeClient, 'runtime')
  await publishRuntimePresence(Object.defineProperty({}, 'setStatus', {
    get: () => { throw new Error('verification read presence') },
  }), 'verify')

  assert.deepEqual(statuses, ['online'])
  const rejection = new Error('presence rejected')
  await assert.rejects(
    publishRuntimePresence({
      setStatus: async () => { throw rejection },
    }, 'runtime'),
    (error) => {
      assert.match(error.message,
        /Cloak runtime presence publication failed: presence rejected/)
      assert.equal(error.cause, rejection)
      return true
    },
  )
  await assert.rejects(publishRuntimePresence({}, 'runtime'),
    /Invalid Cloak runtime presence target/)
  await assert.rejects(publishRuntimePresence(activeClient, 'unknown'),
    /Invalid Cloak runtime presence target/)
})

test('fatal startup classifies terminal login rejections', () => {
  const rejected = Object.assign(new Error('Bot login failed (code -2)'), { loginCode: -2 })
  assert.deepEqual(fatalEnvelope(rejected), {
    type: 'fatal', category: 'credentials_rejected', error: 'Bot login failed (code -2)',
  })
  const outdated = Object.assign(new Error('SDK below backend minimum'), { loginCode: -12 })
  assert.equal(fatalEnvelope(outdated).category, 'sdk_outdated')
  assert.equal(fatalEnvelope(new Error('socket unavailable')).category, 'unavailable')
  assert.equal(terminalDisconnectEnvelope(rejected).category, 'credentials_rejected')
  assert.equal(terminalDisconnectEnvelope(outdated).category, 'sdk_outdated')
  assert.equal(terminalDisconnectEnvelope(new Error('socket unavailable')), null)
  assert.equal(shouldStopAfterStartupFailure('runtime', fatalEnvelope(rejected)), false)
  assert.equal(shouldStopAfterStartupFailure('runtime', fatalEnvelope(outdated)), false)
  assert.equal(shouldStopAfterStartupFailure('verify', fatalEnvelope(rejected)), true)
  assert.equal(shouldStopAfterStartupFailure('runtime', fatalEnvelope(
    new Error('socket unavailable'))), true)
})

test('bridge errors redact JWT-shaped media credentials', () => {
  const envelope = fatalEnvelope(
    new Error('media rejected eyJheader.payload.signature by gateway'))
  assert.equal(envelope.error.includes('eyJheader'), false)
  assert.equal(envelope.error.includes('[credential]'), true)
})

test('ready identity falls back to the bot id when Cloak omits its username', () => {
  assert.deepEqual(readyEnvelope({ id: 'bot-id', username: '' }), {
    type: 'ready', botId: 'bot-id', displayName: 'bot-id',
  })
  assert.equal(readyEnvelope({ id: 'bot-id', username: 'Harness' }).displayName, 'Harness')
  assert.throws(() => readyEnvelope({ id: 'x'.repeat(501), username: 'Harness' }),
    /invalid ready identity/)
  assert.throws(() => readyEnvelope({ id: 'bot-id', username: 'x'.repeat(501) }),
    /invalid ready identity/)
  assert.throws(() => readyEnvelope({ id: 'bot-id', username: 42 }),
    /invalid ready identity/)
  assert.throws(() => readyEnvelope({ id: ' bot-id', username: 'Harness' }),
    /invalid ready identity/)
  assert.throws(() => readyEnvelope({ id: 'bot-id', username: ' ' }),
    /invalid ready identity/)
})

test('administrator grants satisfy every required effective permission', () => {
  const rawPermissions = {
    serverId: 'server', administrator: true, view_text: false,
    message_send: false, embed_link: false, upload_file: false,
    send_in_thread: false, reaction_add: false,
    message_read_history: false, commands: false,
    voice_connect: false,
    voice_listen: false,
    voice_speak: false,
  }
  const permissions = permissionsEnvelope(rawPermissions)
  assert.equal(permissions.viewText, true)
  assert.equal(permissions.messageSend, true)
  assert.equal(permissions.embedLink, true)
  assert.equal(permissions.uploadFile, true)
  assert.equal(permissions.sendInThread, true)
  assert.equal(permissions.reactionAdd, true)
  assert.equal(permissions.messageReadHistory, true)
  assert.equal(permissions.commands, true)
  assert.equal(permissions.voiceConnect, true)
  assert.equal(permissions.voiceListen, true)
  assert.equal(permissions.voiceSpeak, true)
  assert.throws(() => permissionsEnvelope({ serverId: 'x'.repeat(501) }),
    /invalid permissions server identity/)
  assert.throws(() => permissionsEnvelope({ serverId: 42 }),
    /invalid permissions server identity/)
  assert.throws(() => permissionsEnvelope({ ...rawPermissions, serverId: ' server' }),
    /invalid permissions server identity/)
  assert.throws(() => permissionsEnvelope({ ...rawPermissions, administrator: 1 }),
    /invalid permissions metadata/)
})

test('outbound serialization enforces the exact UTF-8 line boundary', () => {
  const emptyBytes = Buffer.byteLength(JSON.stringify({ value: '' }), 'utf8')
  const maximum = 8_388_608
  const exact = serializeOutboundLine({ value: 'x'.repeat(maximum - emptyBytes) })
  assert.equal(Buffer.byteLength(exact, 'utf8'), maximum + 1)
  const pending = new Writable({
    highWaterMark: maximum + 2,
    write() { /* Deliberately retain the write to inspect aggregate backpressure. */ },
  })
  assert.equal(pending.write(exact), true)
  assert.equal(pending.write('{}\n'), false)
  pending.destroy()
  assert.throws(() => serializeOutboundLine({
    value: 'x'.repeat(maximum - emptyBytes + 1),
  }), /output exceeded its size limit/)
  const unicodeExact = serializeOutboundLine({ value: '😀' }, emptyBytes + 4)
  assert.equal(Buffer.byteLength(unicodeExact, 'utf8'), emptyBytes + 5)
  assert.throws(() => serializeOutboundLine({ value: '😀a' }, emptyBytes + 4),
    /output exceeded its size limit/)
})

test('outbound overflow emits one bounded fatal line and quiesces once', () => {
  const lines = []
  let stops = 0
  const emit = createOutboundEmitter((line) => lines.push(line), () => { stops++ }, 100)
  assert.equal(emit({ value: 'x'.repeat(1_000) }), false)
  assert.equal(emit({ type: 'error', error: 'must be suppressed' }), false)
  assert.equal(lines.length, 1)
  assert.equal(stops, 1)
  assert.ok(Buffer.byteLength(lines[0], 'utf8') <= 100)
  assert.deepEqual(JSON.parse(lines[0]), {
    type: 'fatal', error: 'Cloak bridge output exceeded its size limit.',
  })
  assert.throws(() => createOutboundEmitter(() => {}, () => {}, 1), /output limit/)
})

test('outbound backpressure queues only its triggering line then quiesces', () => {
  const lines = []
  let stops = 0
  const emit = createOutboundEmitter((line) => {
    lines.push(line)
    return false
  }, () => { stops++ }, 100)
  assert.equal(emit({ type: 'ready', botId: 'bot', displayName: 'Harness' }), false)
  assert.equal(emit({ type: 'error', error: 'must be suppressed' }), false)
  assert.equal(lines.length, 1)
  assert.deepEqual(JSON.parse(lines[0]), {
    type: 'ready', botId: 'bot', displayName: 'Harness',
  })
  assert.equal(stops, 1)
})

test('invalid correlation identifiers are never reflected in failure envelopes', () => {
  assert.equal(safeCorrelationId('request-1'), 'request-1')
  assert.equal(safeCorrelationId('x'.repeat(101)), null)
  assert.equal(safeCorrelationId(' request-1'), null)
  assert.equal(safeCorrelationId('request\n1'), null)
  assert.equal(safeCorrelationId({ toString: () => 'request-1' }), null)
})

test('outbound commands enforce Cloak DM and server-channel topology', () => {
  const base = { deliveryId: 'delivery', content: 'hello', conversationId: 'conversation',
    threadId: null, groupId: null, replyTo: null, mentions: [] }
  assert.equal(validateSendCommand({ ...base, conversationKind: 'direct',
    scopeId: null, targetUserId: 'user' }).targetUserId, 'user')
  assert.equal(validateSendCommand({ ...base, conversationKind: 'group',
    scopeId: 'server', targetUserId: null, groupId: 'group' }).scopeId, 'server')
  assert.throws(() => validateSendCommand({ ...base, conversationKind: 'direct',
    scopeId: 'server', targetUserId: 'user' }), /Invalid direct/)
  assert.throws(() => validateSendCommand({ ...base, conversationKind: 'direct',
    scopeId: null, targetUserId: 'user', threadId: 'post' }), /Invalid direct/)
  assert.throws(() => validateSendCommand({ ...base, conversationKind: 'group',
    scopeId: null, targetUserId: null }), /Invalid group/)
  assert.equal(validateSendCommand({ ...base, conversationKind: 'group',
    scopeId: 'server', targetUserId: null, threadId: 'post' }).threadId, 'post')
  assert.equal(validateSendCommand({ ...base, conversationKind: 'group',
    scopeId: 'server', targetUserId: null, attachments: [{
      path: '/private/file', fileName: 'report.pdf', kind: 'file',
      mediaType: 'application/pdf', byteLength: 123,
    }] }).attachments.length, 1)
  assert.throws(() => validateSendCommand({ ...base, conversationKind: 'group',
    scopeId: 'server', targetUserId: null, attachments: [{
      path: '/private/file', fileName: 'large.bin', kind: 'file',
      mediaType: null, byteLength: 11 * 1024 * 1024,
    }] }), /Invalid Cloak send/)
})

test('message mutations are bounded, revision-safe, and never trust an author field', () => {
  const edit = messageMutationEnvelope({
    messageId: 'message', serverId: 'server', channelId: 'channel',
    content: 'updated [file:0f01-aaaa:notes.txt]',
  }, 'edit', 'observation-1')
  assert.equal(edit.type, 'message_mutation')
  assert.equal(edit.kind, 'edit')
  assert.equal(edit.content, 'updated')
  assert.deepEqual(edit.attachments, [{
    nativeId: '0f01-aaaa', fileName: 'notes.txt', kind: 'file', mediaType: null,
  }])
  assert.match(edit.eventKey, /^message_edit:[0-9a-f]{64}$/)
  const repeatedValue = messageMutationEnvelope({
    messageId: 'message', serverId: 'server', channelId: 'channel',
    content: 'updated',
  }, 'edit', 'observation-2')
  assert.notEqual(edit.eventKey, repeatedValue.eventKey)
  const removed = messageMutationEnvelope({
    messageId: 'message', serverId: 'server', channelId: 'channel',
  }, 'delete')
  assert.deepEqual(removed, {
    type: 'message_mutation',
    eventKey: removed.eventKey,
    kind: 'delete', messageId: 'message', scopeId: 'server',
    conversationId: 'channel', content: null, attachments: [],
  })
  assert.match(removed.eventKey, /^message_delete:[0-9a-f]{64}$/)
  assert.equal(removed.eventKey, messageMutationEnvelope({
    messageId: 'message', serverId: 'server', channelId: 'channel',
  }, 'delete').eventKey)
  const dmEdit = messageMutationEnvelope({
    messageId: 'dm-message', serverId: null, channelId: 'dm', content: 'updated DM',
  }, 'edit', 'dm-observation')
  assert.equal(dmEdit.scopeId, null)
  assert.equal(dmEdit.conversationId, 'dm')
  assert.throws(() => messageMutationEnvelope({
    messageId: 'message', serverId: 'server', channelId: 'channel', content: '',
  }, 'edit'), /empty, undecryptable/)
})

test('typing commands require an exact server-channel target and boolean state', () => {
  const command = { indicatorId: 'indicator', scopeId: 'server',
    conversationId: 'channel', groupId: 'group', isTyping: true }
  assert.equal(validateTypingCommand(command), command)
  assert.equal(validateTypingCommand({ ...command, stateId: 'stable-turn' }).stateId, 'stable-turn')
  assert.throws(() => validateTypingCommand({ ...command, stateId: '' }), /Invalid Cloak typing/)
  assert.throws(() => validateTypingCommand({ ...command, stateId: 'x'.repeat(101) }), /Invalid Cloak typing/)
  assert.throws(() => validateTypingCommand({ ...command, scopeId: null }),
    /Invalid Cloak typing/)
  assert.throws(() => validateTypingCommand({ ...command, isTyping: 'true' }),
    /Invalid Cloak typing/)
  assert.throws(() => validateTypingCommand({ ...command, groupId: '' }),
    /Invalid Cloak typing/)
})

test('channel discovery validates exact IDs and preserves authoritative Cloak types', () => {
  const command = { operationId: 'operation', scopeId: 'server',
    conversationId: 'channel' }
  assert.equal(validateChannelResolveCommand(command), command)
  assert.throws(() => validateChannelResolveCommand({ ...command, scopeId: null }),
    /channel-resolution/)
  assert.deepEqual(channelEnvelope({ id: 'channel', name: 'Forum', groupId: 'group',
    type: 4 }), {
    id: 'channel', name: 'Forum', groupId: 'group', type: 4,
    typeName: 'FORUM', topology: 'forum',
  })
  assert.equal(channelEnvelope({ id: 'calendar', name: 'Calendar', groupId: 'group',
    type: 2 }).topology, 'unsupported')
  assert.equal(channelEnvelope({ id: 'future', name: 'Future', groupId: 'group',
    type: 99 }).typeName, 'UNKNOWN_99')
  assert.throws(() => channelEnvelope({ id: 'bad', name: '', type: 0 }),
    /invalid channel metadata/)
  const resolve = { operationId: 'operation', scopeId: 'server',
    conversationId: 'channel', threadId: 'thread' }
  assert.equal(validateChannelResolveCommand(resolve), resolve)
  assert.throws(() => validateChannelResolveCommand({ ...resolve, threadId: '' }),
    /Invalid Cloak channel-resolution/)
})

// A Cloak-like page source: rows sorted newest first by (activity, id); `before` keeps rows
// strictly older than it (the exclusive reading of "continues from the oldest sort key").
function activityPages(rows, key) {
  const sorted = [...rows].sort((left, right) => right.lastActiveAt - left.lastActiveAt
    || (left[key] < right[key] ? 1 : left[key] > right[key] ? -1 : 0))
  return (options) => {
    const older = options.before === undefined ? sorted
      : sorted.filter((row) => row.lastActiveAt.getTime() < new Date(options.before).getTime())
    return { [key === 'threadId' ? 'threads' : 'posts']: older.slice(0, options.limit),
      hasMore: older.length > options.limit }
  }
}

test('paging never skips threads or posts that share the cursor timestamp', async () => {
  const tied = new Date('2026-01-01T00:00:00.000Z')
  // 48 newer rows, then four that share one activity time across the page boundary.
  const rows = (key, extra) => [
    ...Array.from({ length: 48 }, (_, index) => ({ [key]: `new-${String(index).padStart(2, '0')}`,
      lastActiveAt: new Date(tied.getTime() + 1000 * (index + 1)), ...extra })),
    ...['tie-d', 'tie-c', 'tie-b', 'tie-a'].map((id) => ({ [key]: id, lastActiveAt: tied, ...extra }))]
  const threads = rows('threadId', { serverId: 'server', parentChannelId: 'parent' })
  const threadPages = activityPages(threads, 'threadId')
  const requests = []
  const threadClient = { async fetchThreads(server, parent, options) { requests.push(options.before); return threadPages(options) } }
  for (const id of ['tie-d', 'tie-c', 'tie-b', 'tie-a'])
    assert.equal((await findThread(threadClient, 'server', 'parent', id))?.threadId, id)
  // The second page asks for everything through the tied millisecond.
  assert.equal(requests.at(-1).getTime(), tied.getTime() + 1)
  const visible = await inspectBindingThreads(threadClient, 'server',
    ['tie-b', 'tie-a', 'absent'].map((threadId) => ({ conversationId: 'parent', threadId })), { remaining: 10 })
  assert.deepEqual([...visible.values()], [true, true, false])

  const posts = rows('postId', { forumChannelId: 'forum' })
  const postPages = activityPages(posts, 'postId')
  const postClient = { async fetchForumPosts(server, forum, options) { return postPages(options) } }
  assert.equal((await findForumPost(postClient, 'server', 'forum', 'tie-a'))?.postId, 'tie-a')
  const recovered = await fetchForumRecoveryPosts(postClient, 'server', 'forum', tied.getTime() - 1)
  assert.deepEqual(recovered.map((post) => post.postId).sort(), posts.map((post) => post.postId).sort())

  // More tied rows than a page holds cannot be paged by time alone; that stays an error.
  const crowd = Array.from({ length: 51 }, (_, index) => ({ threadId: `crowd-${index}`, lastActiveAt: tied,
    serverId: 'server', parentChannelId: 'parent' }))
  const crowdPages = activityPages(crowd, 'threadId')
  await assert.rejects(findThread({ async fetchThreads(server, parent, options) { return crowdPages(options) } },
    'server', 'parent', 'absent'), /did not advance its cursor/)
})

test('fixed-thread discovery pages archived threads and verifies the exact parent', async () => {
  const calls = []
  const thread = {
    threadId: 'wanted', serverId: 'server', parentChannelId: 'parent',
    createdAt: new Date('2026-01-01T00:00:00Z'),
    lastActiveAt: new Date('2026-01-02T00:00:00Z'), pinned: false,
  }
  const activeClient = {
    fetchThreads: async (serverId, channelId, options) => {
      calls.push([serverId, channelId, options])
      return calls.length === 1
        ? { threads: [{ ...thread, threadId: 'newer',
          lastActiveAt: new Date('2026-01-03T00:00:00Z') }], hasMore: true }
        : { threads: [thread], hasMore: false }
    },
  }
  assert.equal((await findThread(activeClient, 'server', 'parent', 'wanted')).threadId,
    'wanted')
  assert.deepEqual(calls, [
    ['server', 'parent', { sort: 'activity', includeArchived: true, limit: 50 }],
    // The next page includes the cursor's own millisecond (rows can share it; see createActivityPager).
    ['server', 'parent', { sort: 'activity', includeArchived: true, limit: 50,
      before: new Date(new Date('2026-01-03T00:00:00Z').getTime() + 1) }],
  ])
  assert.equal(await findThread({ fetchThreads: async () => ({
    threads: [], hasMore: false,
  }) }, 'server', 'parent', 'missing'), null)
  await assert.rejects(findThread({ fetchThreads: async () => ({
    threads: [{ ...thread, parentChannelId: 'other' }], hasMore: false,
  }) }, 'server', 'parent', 'wanted'), /wrong parent/)
  await assert.rejects(findThread({ fetchThreads: async () => ({
    threads: [], hasMore: true,
  }) }, 'server', 'parent', 'missing'), /did not advance/)
})

test('binding-save thread lookup matches only the exact thread ID Cloak reports', async () => {
  // The SDK reports thread IDs undashed and lower-case, inbound messages carry that form, and Core
  // routes by exact match. A dashed or upper-case spelling would save a binding that never routes,
  // so channel resolution must not match it the way the visibility probe's normalized keys do.
  const threadId = '0123456789abcdef0123456789abcdef'
  const activeClient = { fetchThreads: async () => ({ hasMore: false, threads: [{
    threadId, serverId: 'server', parentChannelId: 'parent', lastActiveAt: new Date(0) }] }) }
  assert.equal((await findThread(activeClient, 'server', 'parent', threadId))?.threadId, threadId)
  for (const spelling of ['01234567-89ab-cdef-0123-456789abcdef', threadId.toUpperCase()])
    assert.equal(await findThread(activeClient, 'server', 'parent', spelling), null, spelling)
})

test('forum polling accepts only bounded, unique configured parent channels', () => {
  const command = { type: 'forum_targets', targets: [
    { scopeId: 'server', conversationId: 'forum' },
  ] }
  assert.equal(validateForumTargetsCommand(command), command)
  assert.equal(validateForumTargetsCommand({ type: 'forum_targets', targets: [] }).targets.length, 0)
  assert.throws(() => validateForumTargetsCommand({ targets: [
    { scopeId: 'server', conversationId: 'forum' },
    { scopeId: 'server', conversationId: 'forum' },
  ] }), /Duplicate/)
  assert.throws(() => validateForumTargetsCommand({ targets: [
    { scopeId: '', conversationId: 'forum' },
  ] }), /Invalid/)
  assert.throws(() => validateForumTargetsCommand({
    targets: Array.from({ length: 101 }, (_, index) => ({
      scopeId: 'server', conversationId: `forum-${index}`,
    })),
  }), /Invalid/)
})

test('new forum targets start now while same-process reconfiguration retains catch-up state', () => {
  const targets = new Map()
  const command = { type: 'forum_targets', targets: [
    { scopeId: 'server', conversationId: 'forum' },
  ] }
  const desired = reconcileForumTargets(targets, command, 1_000)
  const key = JSON.stringify(['server', 'forum'])
  const target = targets.get(key)
  assert.deepEqual([...desired], [key])
  assert.equal(target.scanFloor, 1_000)
  assert.deepEqual([...target.postCursors], [])

  // A failed poll records its warning without advancing this cursor. A target
  // refresh after an in-process reconnect must retain that exact state so the
  // next successful poll can consume only rows newer than the observed floor.
  target.lastError = 'transient poll failure'
  target.postCursors.set('post', historyCursor(1_100))
  assert.equal(reconcileForumTargets(targets, command, 9_000).has(key), true)
  assert.equal(targets.get(key), target)
  assert.equal(target.scanFloor, 1_000)
  assert.deepEqual(target.postCursors.get('post'), historyCursor(1_100))
  assert.equal(target.lastError, 'transient poll failure')
  assert.deepEqual(historyRecoveryBatch([
    { messageId: 'old', createdAt: new Date(1_100) },
    { messageId: 'missed-while-disconnected', createdAt: new Date(1_200) },
  ], target.postCursors.get('post')).messages.map((message) => message.messageId),
  ['missed-while-disconnected'])
})

test('binding targets validate bounded provider-neutral topology without ambiguous routes', () => {
  const targets = [
    { scopeId: 'server', conversationId: 'text', threadId: null,
      conversationKind: 'group', routingMode: 'single', channelMode: 'text' },
    { scopeId: null, conversationId: 'dm', threadId: null,
      conversationKind: 'direct', routingMode: 'single', channelMode: 'text' },
    { scopeId: 'server', conversationId: 'forum', threadId: null,
      conversationKind: 'group', routingMode: 'subconversation', channelMode: 'text' },
    { scopeId: 'server', conversationId: 'voice', threadId: null,
      conversationKind: 'group', routingMode: 'single', channelMode: 'voice' },
  ]
  const command = { type: 'binding_targets', targets }
  assert.equal(validateBindingTargetsCommand(command), command)
  assert.throws(() => validateBindingTargetsCommand({ ...command,
    targets: [...targets, { ...targets[0] }] }), /Duplicate/)
  assert.throws(() => validateBindingTargetsCommand({ ...command,
    targets: [targets[0], {
      ...targets[0], scopeId: 'SER-VER', conversationId: 'TE-XT',
    }] }), /Duplicate/)
  assert.throws(() => validateBindingTargetsCommand({ ...command,
    targets: [{ ...targets[1], scopeId: 'server' }] }), /Invalid/)
  assert.throws(() => validateBindingTargetsCommand({ ...command,
    targets: [{ ...targets[2], threadId: 'thread' }] }), /Invalid/)
  assert.throws(() => validateBindingTargetsCommand({ ...command,
    targets: [{ ...targets[3], routingMode: 'subconversation' }] }), /Invalid/)
  assert.throws(() => validateBindingTargetsCommand({ ...command,
    targets: Array.from({ length: 101 }, (_, index) => ({
      ...targets[0], conversationId: `channel-${index}`,
    })) }), /Invalid/)
})

test('binding visibility trusts a successful server-filtered metadata snapshot', async () => {
  let fetches = 0
  const target = { scopeId: 'server', conversationId: 'text', threadId: null,
    conversationKind: 'group', routingMode: 'single', channelMode: 'text' }
  const observations = await inspectBindingScope({
    fetchChannels: async () => {
      fetches++
      return [{ id: 'text', type: ChannelType.TEXT }]
    },
  }, 'server', [target])
  assert.equal(fetches, 1)
  assert.deepEqual(observations, [{ scopeId: 'server', conversationId: 'text',
    threadId: null, available: true, reason: null }])
  await assert.rejects(() => inspectBindingScope({
    fetchChannels: async () => [{ id: null, type: ChannelType.TEXT }],
  }, 'server', [target]), /invalid channel metadata/)
  await assert.rejects(() => inspectBindingScope({
    fetchChannels: async () => [
      { id: 'same-id', type: ChannelType.TEXT },
      { id: 'sameid', type: ChannelType.VOICE },
    ],
  }, 'server', [target]), /duplicate channel metadata/)
})

test('pre-ready binding configuration stays inert and initial ready reconciles metadata only', async () => {
  let runtime
  let fetches = 0
  let historyReads = 0
  const events = []
  const target = { scopeId: 'server', conversationId: 'text', threadId: null,
    conversationKind: 'group', routingMode: 'single', channelMode: 'text' }
  const activeClient = {
    fetchChannels: async () => {
      fetches++
      return [{ id: 'text', type: ChannelType.TEXT }]
    },
    fetchMessages: async () => { historyReads++; return [] },
  }
  runtime = createBindingRuntime(activeClient, {
    emitEvent: (event) => events.push(event),
  })
  const command = { type: 'binding_targets', targets: [target] }
  runtime.configure(command)
  assert.equal(runtime.permissionVerdict('server', 'stable-verdict'), true)
  await runtime.settled()
  assert.equal(fetches, 0)
  assert.equal(historyReads, 0)
  assert.deepEqual(events, [])
  assert.equal(runtime.initialReady(), true)
  assert.equal(runtime.initialReady(), false)
  await runtime.settled()
  assert.equal(fetches, 1)
  assert.equal(historyReads, 0)
  assert.deepEqual(events.map((event) => [
    event.observations[0].available, event.observations[0].reason,
  ]), [[true, null]])
  assert.equal(runtime.configure(command), false)
  await runtime.settled()
  assert.equal(fetches, 1)
  assert.equal(historyReads, 0)
  assert.equal(events.some((event) => event.type === 'disconnect_recovery'), false)
})

test('thread recovery requires a current exact text-thread or sub-conversation target', async () => {
  const target = (conversationId, threadId, routingMode = 'single', channelMode = 'text') =>
    ({ scopeId: 'server', conversationId, threadId, conversationKind: 'group', routingMode, channelMode })
  const runtime = createBindingRuntime({ fetchChannels: async () => [] }, { emitEvent: () => {} })
  runtime.configure({ type: 'binding_targets', targets: [target('fixed', 'thread-one'),
    target('parent', null, 'subconversation'), target('root', null), target('voice', null, 'single', 'voice')] })
  const thread = (parentChannelId, threadId = 'thread-one', serverId = 'server') => ({ serverId, parentChannelId, threadId })
  assert.equal(runtime.threadRecoveryAllowed(thread('fixed')), false)
  runtime.initialReady()
  await runtime.settled()
  assert.equal(runtime.threadRecoveryAllowed(thread('fixed')), true)
  assert.equal(runtime.threadRecoveryAllowed(thread('fixed', 'THREADONE', 'SERVER')), true)
  assert.equal(runtime.threadRecoveryAllowed(thread('fixed', 'other')), false)
  assert.equal(runtime.threadRecoveryAllowed(thread('parent', 'any-child')), true)
  assert.equal(runtime.threadRecoveryAllowed(thread('root')), false)
  assert.equal(runtime.threadRecoveryAllowed(thread('voice')), false)
  assert.equal(runtime.threadRecoveryAllowed(thread('fixed', 'thread-one', 'other-server')), false)
  runtime.disconnected()
  assert.equal(runtime.threadRecoveryAllowed(thread('fixed')), false)
  runtime.stop()
  await runtime.settled()
})

test('binding permission changes during a probe coalesce one fresh snapshot', async () => {
  let runtime
  let fetches = 0
  const events = []
  const target = { scopeId: 'server', conversationId: 'text', threadId: null,
    conversationKind: 'group', routingMode: 'single', channelMode: 'text' }
  const activeClient = {
    fetchChannels: async () => {
      fetches++
      if (fetches === 1)
        runtime.permissionVerdict('server', 'changed-verdict')
      return [{ id: 'text', type: ChannelType.TEXT }]
    },
    fetchMessages: async () => [],
  }
  runtime = createBindingRuntime(activeClient, {
    emitEvent: (event) => events.push(event),
  })
  runtime.configure({ type: 'binding_targets', targets: [target] })
  runtime.initialReady()
  await runtime.settled()
  assert.equal(fetches, 2)
  assert.deepEqual(events.map((event) => [
    event.observations[0].available, event.observations[0].reason,
  ]), [[true, null]])
})

test('binding visibility reports the authoritative filtered metadata snapshot', async () => {
  let fetches = 0
  const base = { scopeId: 'server', threadId: null, conversationKind: 'group',
    routingMode: 'single', channelMode: 'text' }
  const targets = [
    { ...base, conversationId: 'visible' },
    { ...base, conversationId: 'hidden' },
    { ...base, conversationId: 'gone' },
    { ...base, conversationId: 'wrong' },
    { ...base, conversationId: 'parent', threadId: 'missing' },
    { ...base, conversationId: 'voice', channelMode: 'voice' },
  ]
  const activeClient = {
    fetchChannels: async () => {
      fetches++
      return [
        { id: 'visible', type: ChannelType.TEXT },
        { id: 'wrong', type: ChannelType.VOICE },
        { id: 'parent', type: ChannelType.TEXT },
        { id: 'voice', type: ChannelType.VOICE },
      ]
    },
    fetchThreads: async () => ({ threads: [], hasMore: false }),
  }
  const observations = await inspectBindingScope(
    activeClient, 'server', targets)
  assert.equal(fetches, 1)
  assert.deepEqual(observations.map(({ conversationId, available, reason }) =>
    [conversationId, available, reason]), [
    ['visible', true, null],
    ['hidden', false, 'conversation_unavailable'],
    ['gone', false, 'conversation_unavailable'],
    ['wrong', false, 'conversation_type_mismatch'],
    ['parent', false, 'subconversation_unavailable'],
    ['voice', true, null],
  ])
})

test('binding visibility scans fixed threads once per shared parent', async () => {
  let threadPages = 0
  const base = { scopeId: 'server', conversationId: 'parent',
    conversationKind: 'group', routingMode: 'single', channelMode: 'text' }
  const targets = [
    { ...base, threadId: 'first' },
    { ...base, threadId: 'second' },
  ]
  const observations = await inspectBindingScope({
    fetchChannels: async () => [{ id: 'parent', type: ChannelType.TEXT }],
    fetchThreads: async () => {
      threadPages++
      return { threads: targets.map((target) => ({
        threadId: target.threadId, serverId: 'server', parentChannelId: 'parent',
      })), hasMore: false }
    },
  }, 'server', targets)
  assert.equal(threadPages, 1)
  assert.deepEqual(observations.map(({ available, reason }) => [available, reason]), [
    [true, null], [true, null],
  ])
})

test('binding reconciliation shares one fair 100-page thread budget across scopes', async () => {
  const pagesByScope = new Map()
  const events = []
  const targets = ['server-a', 'server-b'].map((scopeId) => ({
    scopeId, conversationId: 'parent', threadId: 'deep-thread',
    conversationKind: 'group', routingMode: 'single', channelMode: 'text',
  }))
  const runtime = createBindingRuntime({
    fetchChannels: async () => [{ id: 'parent', type: ChannelType.TEXT }],
    fetchThreads: async (scopeId) => {
      const count = (pagesByScope.get(scopeId) ?? 0) + 1
      pagesByScope.set(scopeId, count)
      return { threads: [{
        threadId: `other-${count}`, serverId: scopeId, parentChannelId: 'parent',
        lastActiveAt: new Date(1_000_000 - count), pinned: false,
      }], hasMore: true }
    },
    fetchMessages: async () => [],
  }, { emitEvent: (event) => events.push(event) })
  runtime.configure({ type: 'binding_targets', targets })
  runtime.permissionVerdict('server-a')
  runtime.permissionVerdict('server-b')
  runtime.initialReady()
  await runtime.settled()
  assert.deepEqual([...pagesByScope.entries()], [
    ['server-a', 50], ['server-b', 50],
  ])
  assert.equal([...pagesByScope.values()].reduce((total, count) => total + count), 100)
  assert.deepEqual(events.map((event) => [
    event.observations[0].available, event.observations[0].reason,
  ]), [[false, 'visibility_unknown'], [false, 'visibility_unknown']])
})

test('a stopped binding runtime abandons the rest of its visibility batch', async () => {
  let runtime
  const probed = []
  const events = []
  const targets = ['server-a', 'server-b', 'server-c'].map((scopeId) => ({
    scopeId, conversationId: 'text', threadId: null,
    conversationKind: 'group', routingMode: 'single', channelMode: 'text',
  }))
  runtime = createBindingRuntime({
    fetchChannels: async (scopeId) => {
      probed.push(scopeId)
      // Shutdown begins while the first scope is being read.
      runtime.stop()
      return [{ id: 'text', type: ChannelType.TEXT }]
    },
    fetchMessages: async () => [],
  }, { emitEvent: (event) => events.push(event) })
  runtime.configure({ type: 'binding_targets', targets })
  for (const target of targets) runtime.permissionVerdict(target.scopeId)
  runtime.initialReady()
  await runtime.settled()
  assert.deepEqual(probed, ['server-a'])
  assert.deepEqual(events, [])
})

test('shutdown closes and joins every command queue', async () => {
  // Admission after shutdown and joined work both depend on quiesce() reaching each queue, so the
  // one list it walks must name every queue the bridge creates.
  const source = await readFile(new URL('./bridge.mjs', import.meta.url), 'utf8')
  const created = [...source.matchAll(/^const (\w+) = createBoundedSerialQueue\(/gm)].map((match) => match[1])
  const listed = /^const commandQueues = \[([^\]]*)\]/m.exec(source)?.[1].split(',').map((name) => name.trim())
  assert.ok(created.length >= 6)
  assert.deepEqual([...(listed ?? [])].sort(), [...created].sort())
  assert.match(source, /for \(const queue of commandQueues\) queue\.close\(\)/)
  assert.match(source, /\.\.\.commandQueues\.map\(queue => queue\.settled\(\)\)/)
})

test('replies keep one ordered queue that no download or channel resolution waits in', async () => {
  // Core waits 2 minutes for a send, 30 s for typing and channel resolution; a download may take
  // 90 s. The dispatcher must keep reply-ordered commands together and the slow reads apart.
  const source = await readFile(new URL('./bridge.mjs', import.meta.url), 'utf8')
  const queueOf = (handler) => {
    const found = [...source.matchAll(new RegExp(`(\\w+)\\.run\\(\\(\\) => ${handler}\\(`, 'g'))].map((match) => match[1])
    assert.equal(found.length, 1, handler)
    return found[0]
  }
  const ordered = ['handleSend', 'handleTyping', 'handleActivity', 'handleQuestionRetire'].map(queueOf)
  assert.deepEqual(new Set(ordered), new Set(['sendQueue']))
  const download = queueOf('handleAttachmentDownload')
  const resolution = queueOf('handleChannelResolve')
  assert.notEqual(download, 'sendQueue')
  assert.notEqual(resolution, 'sendQueue')
  assert.notEqual(download, resolution)
  // Each on a serial queue of its own (one download body in memory at a time).
  const users = (queue) => [...source.matchAll(new RegExp(`\\b${queue}\\.run(Internal)?\\(`, 'g'))].length
  assert.equal(users(download), 1)
  assert.equal(users(resolution), 1)
  assert.match(source, new RegExp(`^const ${download} = createBoundedSerialQueue\\(`, 'm'))
})

test('binding reconciliation coalesces target configuration with a permission signal', async () => {
  let fetches = 0
  const events = []
  const errors = []
  const target = { scopeId: 'server', conversationId: 'text', threadId: null,
    conversationKind: 'group', routingMode: 'single', channelMode: 'text' }
  const runtime = createBindingRuntime({
    fetchChannels: async () => {
      fetches++
      return [{ id: 'text', type: ChannelType.TEXT }]
    },
    fetchMessages: async () => { throw new Error('cold-start history read') },
  }, { emitEvent: (event) => events.push(event), emitError: (error) => errors.push(error),
    now: () => Date.parse('2026-09-04T12:00:00Z') })
  runtime.configure({ type: 'binding_targets', targets: [target] })
  runtime.permissionVerdict('server')
  runtime.initialReady()
  await runtime.settled()
  assert.equal(fetches, 1)
  assert.equal(events.length, 1)
  assert.equal(events[0].observations[0].available, true)
  assert.ok(Number.isFinite(Date.parse(events[0].observedAt)))
  assert.deepEqual(errors, [])
  // Reconfiguration with byte-identical targets does not perform extra work,
  // and a cold start never asks for message history.
  assert.equal(runtime.configure({ type: 'binding_targets', targets: [target] }), false)
  await runtime.settled()
  assert.equal(fetches, 1)
})

test('transient binding probe failures emit unknown then a definitive success', async () => {
  let fail = false
  const events = []
  const errors = []
  const target = { scopeId: 'server', conversationId: 'text', threadId: null,
    conversationKind: 'group', routingMode: 'single', channelMode: 'text' }
  const runtime = createBindingRuntime({
    fetchChannels: async () => {
      if (fail) throw new Error('temporary failure')
      return [{ id: 'text', type: ChannelType.TEXT }]
    },
    fetchMessages: async () => [],
  }, { emitEvent: (event) => events.push(event), emitError: (error) => errors.push(error) })
  runtime.configure({ type: 'binding_targets', targets: [target] })
  runtime.permissionVerdict('server')
  runtime.initialReady()
  await runtime.settled()
  fail = true
  runtime.permissionVerdict('server')
  await runtime.settled()
  fail = false
  runtime.permissionVerdict('server')
  await runtime.settled()
  assert.equal(events.length, 3)
  assert.deepEqual(events.map((event) => [
    event.observations[0].available, event.observations[0].reason,
  ]), [[true, null], [false, 'visibility_unknown'], [true, null]])
  assert.deepEqual(errors, [])
})

test('binding visibility retries a stable permission verdict and clears its warning', async () => {
  const clock = fakeTimers()
  let fail = true
  let fetches = 0
  const events = []
  const target = { scopeId: 'server', conversationId: 'text', threadId: null,
    conversationKind: 'group', routingMode: 'single', channelMode: 'text' }
  const runtime = createBindingRuntime({
    fetchChannels: async () => {
      fetches++
      if (fail) throw new Error('temporary server-select failure')
      return [{ id: 'text', type: ChannelType.TEXT }]
    },
    fetchMessages: async () => [],
  }, { emitEvent: (event) => events.push(event),
    setTimer: clock.setTimer, clearTimer: clock.clearTimer })
  runtime.configure({ type: 'binding_targets', targets: [target] })
  runtime.permissionVerdict('server', 'stable-op-614')
  runtime.initialReady()
  await runtime.settled()
  assert.deepEqual(events.map((event) => event.observations[0].reason),
    ['visibility_unknown'])
  assert.deepEqual(clock.active().map((timer) => timer.delay), [1_000])

  fail = false
  assert.equal(runtime.permissionVerdict('server', 'stable-op-614'), true)
  await runtime.settled()
  assert.equal(fetches, 2)
  assert.deepEqual(events.map((event) => [
    event.observations[0].available, event.observations[0].reason,
  ]), [[false, 'visibility_unknown'], [true, null]])
  assert.deepEqual(clock.active(), [])

  fail = true
  runtime.refreshScope('server', 'text')
  await runtime.settled()
  assert.deepEqual(clock.active().map((timer) => timer.delay), [1_000])
  runtime.disconnected()
  assert.deepEqual(clock.active(), [])
  runtime.stop()
})

test('binding visibility retry waves are account-wide, bounded, and unaffected by unrelated verdicts', async () => {
  const clock = fakeTimers()
  const fetches = new Map()
  const targets = ['server-a', 'server-b'].map((scopeId) => ({
    scopeId, conversationId: 'text', threadId: null,
    conversationKind: 'group', routingMode: 'single', channelMode: 'text',
  }))
  const runtime = createBindingRuntime({
    fetchChannels: async (scopeId) => {
      fetches.set(scopeId, (fetches.get(scopeId) ?? 0) + 1)
      throw new Error('still unavailable')
    },
    fetchMessages: async () => [],
  }, { emitEvent: () => {}, setTimer: clock.setTimer, clearTimer: clock.clearTimer })
  runtime.configure({ type: 'binding_targets', targets })
  runtime.initialReady()
  await runtime.settled()
  assert.deepEqual(clock.active().map((timer) => timer.delay), [1_000])
  const retryTimer = clock.active()[0]
  assert.equal(runtime.permissionVerdict('unconfigured', 'unrelated-verdict'), false)
  assert.equal(clock.active()[0], retryTimer)

  const delays = []
  for (let attempt = 0; attempt < 3; attempt++) {
    const [timer] = clock.active()
    delays.push(timer.delay)
    clock.fire(timer)
    await runtime.settled()
  }
  assert.deepEqual(delays, [1_000, 5_000, 30_000])
  assert.deepEqual([...fetches.entries()], [['server-a', 4], ['server-b', 4]])
  assert.deepEqual(clock.active(), [])
})

test('binding missed-wakeup reconciliation does not arm a redundant retry', async () => {
  const clock = fakeTimers()
  let releaseSecond
  const secondGate = new Promise((resolve) => { releaseSecond = resolve })
  let fetches = 0
  const events = []
  let runtime
  const target = { scopeId: 'server', conversationId: 'text', threadId: null,
    conversationKind: 'group', routingMode: 'single', channelMode: 'text' }
  runtime = createBindingRuntime({
    fetchChannels: async () => {
      fetches++
      if (fetches === 1) throw new Error('transient select failure')
      await secondGate
      return [{ id: 'text', type: ChannelType.TEXT }]
    },
    fetchMessages: async () => [],
  }, {
    emitEvent: (event) => {
      events.push(event)
      if (events.length === 1) {
        runtime.permissionVerdict('server', 'stable-verdict')
        runtime.refreshScope('server', 'text')
      }
    },
    setTimer: clock.setTimer,
    clearTimer: clock.clearTimer,
  })
  runtime.configure({ type: 'binding_targets', targets: [target] })
  runtime.initialReady()
  await new Promise((resolve) => setImmediate(resolve))
  assert.equal(fetches, 2)
  assert.deepEqual(clock.active(), [])
  releaseSecond()
  await runtime.settled()
  assert.equal(fetches, 2)
  assert.deepEqual(events.map((event) => [
    event.observations[0].available, event.observations[0].reason,
  ]), [[false, 'visibility_unknown'], [true, null]])
  assert.deepEqual(clock.active(), [])
})

test('binding topology and configuration changes suppress stale visibility results', async () => {
  let releaseThread
  const threadGate = new Promise((resolve) => { releaseThread = resolve })
  let firstThreadRead = true
  let fetches = 0
  const events = []
  const fixed = { scopeId: 'server', conversationId: 'parent', threadId: 'fixed',
    conversationKind: 'group', routingMode: 'single', channelMode: 'text' }
  const runtime = createBindingRuntime({
    fetchChannels: async () => {
      fetches++
      return [{ id: 'parent', type: ChannelType.TEXT },
        { id: 'replacement', type: ChannelType.TEXT }]
    },
    fetchThreads: async () => {
      if (firstThreadRead) {
        firstThreadRead = false
        await threadGate
        return { threads: [{ threadId: 'fixed', serverId: 'server',
          parentChannelId: 'parent' }], hasMore: false }
      }
      return { threads: [], hasMore: false }
    },
    fetchMessages: async () => [],
  }, { emitEvent: (event) => events.push(event) })
  runtime.configure({ type: 'binding_targets', targets: [fixed] })
  runtime.permissionVerdict('server', 'stable')
  runtime.initialReady()
  await new Promise((resolve) => setImmediate(resolve))
  assert.equal(runtime.refreshScope('server', 'parent', 'fixed'), true)
  releaseThread()
  await runtime.settled()
  assert.equal(fetches, 2)
  assert.deepEqual(events.map((event) => [event.observations[0].available,
    event.observations[0].reason]), [[false, 'subconversation_unavailable']])

  let releaseOld
  const oldGate = new Promise((resolve) => { releaseOld = resolve })
  let blockOld = true
  const replacementEvents = []
  const replacing = createBindingRuntime({
    fetchChannels: async () => {
      if (blockOld) { blockOld = false; await oldGate }
      return [{ id: 'old', type: ChannelType.TEXT },
        { id: 'replacement', type: ChannelType.TEXT }]
    },
    fetchMessages: async () => [],
  }, { emitEvent: (event) => replacementEvents.push(event) })
  replacing.configure({ type: 'binding_targets', targets: [{ ...fixed,
    conversationId: 'old', threadId: null }] })
  replacing.permissionVerdict('server', 'stable')
  replacing.initialReady()
  await new Promise((resolve) => setImmediate(resolve))
  replacing.configure({ type: 'binding_targets', targets: [{ ...fixed,
    conversationId: 'replacement', threadId: null }] })
  releaseOld()
  await replacing.settled()
  assert.deepEqual(replacementEvents.map((event) =>
    event.observations[0].conversationId), ['replacement'])
})

test('binding reconnect discards an old metadata probe and performs one fresh pass', async () => {
  let releaseFirst
  const firstGate = new Promise((resolve) => { releaseFirst = resolve })
  let fetches = 0
  const events = []
  let runtime
  const target = { scopeId: 'server', conversationId: 'text', threadId: null,
    conversationKind: 'group', routingMode: 'single', channelMode: 'text' }
  runtime = createBindingRuntime({
    fetchChannels: async () => {
      fetches++
      if (fetches === 1) await firstGate
      return [{ id: 'text', type: ChannelType.TEXT }]
    },
    fetchMessages: async () => [],
  }, { emitEvent: (event) => events.push(event) })
  runtime.configure({ type: 'binding_targets', targets: [target] })
  runtime.permissionVerdict('server', 'initial-verdict')
  runtime.initialReady()
  await new Promise((resolve) => setImmediate(resolve))
  runtime.disconnected(1_000)
  runtime.reconnected(2_000)
  releaseFirst()
  await runtime.settled()
  assert.equal(fetches, 2)
  assert.deepEqual(events.map((event) => event.type).sort(), [
    'binding_visibility', 'disconnect_recovery',
  ])
  assert.equal(events.find((event) => event.type === 'binding_visibility')
    .observations[0].available, true)
})

test('binding topology refresh is exact and coalesces only matching configured targets', async () => {
  let fetches = 0
  let threadPresent = true
  const events = []
  const target = { scopeId: 'server', conversationId: 'parent', threadId: 'fixed',
    conversationKind: 'group', routingMode: 'single', channelMode: 'text' }
  const runtime = createBindingRuntime({
    fetchChannels: async () => {
      fetches++
      return [{ id: 'parent', type: ChannelType.TEXT }]
    },
    fetchThreads: async () => ({ threads: threadPresent ? [{
      threadId: 'fixed', serverId: 'server', parentChannelId: 'parent',
    }] : [], hasMore: false }),
    fetchMessages: async () => [],
  }, { emitEvent: (event) => events.push(event) })
  runtime.configure({ type: 'binding_targets', targets: [target] })
  runtime.permissionVerdict('server')
  runtime.initialReady()
  await runtime.settled()
  assert.equal(fetches, 1)
  assert.equal(events.at(-1).observations[0].available, true)

  assert.equal(runtime.refreshScope('server', 'unrelated'), false)
  assert.equal(runtime.refreshScope('server', 'parent', 'other-thread'), false)
  await runtime.settled()
  assert.equal(fetches, 1)

  threadPresent = false
  assert.equal(runtime.refreshScope('server', 'parent', 'fixed'), true)
  assert.equal(runtime.refreshScope('server', 'parent', 'fixed'), true)
  await runtime.settled()
  assert.equal(fetches, 2)
  assert.deepEqual(events.at(-1).observations.map((observation) => [
    observation.available, observation.reason,
  ]), [[false, 'subconversation_unavailable']])
})

test('topology refresh maps scope, conversation, and fixed-thread corrections exactly', () => {
  const calls = []
  const runtime = { refreshScope: (...args) => { calls.push(args); return true } }
  assert.equal(refreshBindingAfterTopology(runtime, {
    kind: 'scope_available', scopeId: 'server',
  }), true)
  assert.equal(refreshBindingAfterTopology(runtime, {
    kind: 'scope_changed', scopeId: 'server',
  }), true)
  assert.equal(refreshBindingAfterTopology(runtime, {
    kind: 'scope_unavailable', scopeId: 'server',
  }), false)
  assert.equal(refreshBindingAfterTopology(runtime, {
    kind: 'conversation_unavailable', scopeId: 'server', conversationId: 'parent',
  }), true)
  assert.equal(refreshBindingAfterTopology(runtime, {
    kind: 'subconversation_changed', scopeId: 'server',
    conversationId: 'parent', subconversationId: 'fixed',
  }), true)
  assert.deepEqual(calls, [
    ['server'], ['server'], ['server', 'parent'], ['server', 'parent', 'fixed'],
  ])
})

test('topology and binding visibility share monotonic same-millisecond observations', async () => {
  const at = Date.parse('2099-01-01T00:00:00Z')
  const topology = topologyEnvelope('scope_changed', { serverId: 'server' }, at)
  const events = []
  const target = { scopeId: 'server', conversationId: 'text', threadId: null,
    conversationKind: 'group', routingMode: 'single', channelMode: 'text' }
  const runtime = createBindingRuntime({
    fetchChannels: async () => [{ id: 'text', type: ChannelType.TEXT }],
    fetchMessages: async () => [],
  }, { now: () => at, emitEvent: (event) => events.push(event) })
  runtime.configure({ type: 'binding_targets', targets: [target] })
  runtime.permissionVerdict('server')
  runtime.initialReady()
  await runtime.settled()
  assert.equal(events.length, 1)
  assert.ok(Date.parse(events[0].observedAt) > Date.parse(topology.occurredAt))
})

test('disconnect recovery selects only the exact observed interval in chronological order', async () => {
  const from = Date.parse('2026-09-04T12:00:00Z')
  const through = from + 10_000
  const rows = [
    { messageId: 'after', createdAt: new Date(through + 1) },
    { messageId: 'middle', createdAt: new Date(from + 5_000) },
    { messageId: 'before', createdAt: new Date(from - 1) },
    { messageId: 'first', createdAt: new Date(from) },
    { messageId: 'last', createdAt: new Date(through) },
    { messageId: 'middle', createdAt: new Date(from + 5_000) },
    { messageId: 'invalid', createdAt: null },
  ]
  assert.deepEqual(selectDisconnectRecoveryMessages(rows, from, through)
    .map((message) => message.messageId), ['first', 'middle', 'last'])

  const ingested = []
  const target = { scopeId: 'server', conversationId: 'text', threadId: null,
    conversationKind: 'group', routingMode: 'single', channelMode: 'text' }
  const result = await recoverDisconnectWindow({
    fetchMessages: async () => rows,
  }, [target], from, through,
  (message, recovered) => { ingested.push([message.messageId, recovered]); return true })
  assert.deepEqual(ingested, [
    ['first', true], ['middle', true], ['last', true],
  ])
  assert.deepEqual(result, { complete: true, recovered: 3, warning: null })
})

// Cloak's history wire as the pinned SDK pages it (Client.pageHistory, which fetchMessages runs): the oldest 25 rows
// strictly after a millisecond. `rowsFor(options)` is the history the fetchMessages options name, oldest first.
const HISTORY_WIRE_ROWS = 25
function sdkHistory(rowsFor, wireReads = []) {
  return (_scope, _conversation, options) => Client.prototype.pageHistory.call({
    enqueue: (action) => action(),
    transport: { request: async ([op, after, direction]) => {
      assert.equal(op, Op.REQUEST_MORE_MESSAGES_FROM_CHANNEL)
      assert.equal(direction, 2)
      wireReads.push(after)
      return rowsFor(options).filter((message) => message.createdAt.getTime() > after).slice(0, HISTORY_WIRE_ROWS)
    } },
  }, async () => (page) => page, Math.max(1, options.limit ?? 50), options, null)
}

test('disconnect recovery shares one fair account-wide read and row budget', async () => {
  const from = Date.parse('2026-09-04T10:00:00Z')
  const through = from + 2 * 60 * 60_000
  const calls = []
  const base = { scopeId: 'server', threadId: null,
    conversationKind: 'group', routingMode: 'single', channelMode: 'text' }
  const targets = ['a', 'b', 'c'].map((conversationId) => ({
    ...base, conversationId,
  }))
  const result = await recoverDisconnectWindow({
    fetchMessages: async (_scope, conversationId, { after, limit }) => {
      calls.push(conversationId)
      assert.equal(limit, HISTORY_WIRE_ROWS)
      return Array.from({ length: limit }, (_, index) => ({
        messageId: `${conversationId}-${after.getTime()}-${index}`,
        createdAt: new Date(after.getTime() + index + 1),
      }))
    },
  }, targets, from, through, () => true)
  // 40 one-page reads: the same 1,000 rows and wire reads as ten 100-row SDK reads.
  assert.equal(calls.length, 40)
  assert.deepEqual(calls.slice(0, 6), ['a', 'b', 'c', 'a', 'b', 'c'])
  assert.equal(calls.filter((value) => value === 'a').length, 14)
  assert.equal(calls.filter((value) => value === 'b').length, 13)
  assert.equal(calls.filter((value) => value === 'c').length, 13)
  assert.equal(result.recovered, 1_000)
  assert.equal(result.complete, false)
  assert.match(result.warning, /most recent hour/)
  assert.match(result.warning, /account-wide limit of 40 history pages\/1,000 rows/)
})

test('disconnect recovery reports a target read failure as incomplete', async () => {
  const target = { scopeId: 'server', conversationId: 'text', threadId: null,
    conversationKind: 'group', routingMode: 'single', channelMode: 'text' }
  const result = await recoverDisconnectWindow({
    fetchMessages: async () => { throw new Error('history unavailable') },
  }, [target], 1_000, 2_000, () => true)
  assert.equal(result.complete, false)
  assert.equal(result.recovered, 0)
  assert.match(result.warning, /history unavailable/)
})

// A channel or thread history read through the pinned SDK's paging (sdkHistory), and what recovery ingested.
function disconnectHistory(times, threadId = null) {
  const rows = times.map((at, index) => ({ messageId: `row-${index + 1}`, createdAt: new Date(at) }))
  const wireReads = []
  const ingested = []
  return {
    wireReads, ingested,
    target: { scopeId: 'server', conversationId: 'text', threadId,
      conversationKind: 'group', routingMode: 'single', channelMode: 'text' },
    client: { fetchMessages: sdkHistory((options) => {
      assert.equal(options.threadId, threadId ?? undefined)
      return rows
    }, wireReads) },
    ingest: (message, recovered) => { assert.equal(recovered, true); ingested.push(message.messageId); return true },
  }
}

// Cloak's history cursor is a millisecond, and rows can share one. Ten rows of one millisecond straddle the first
// 25-row wire page: the rest of them must still be read, once.
test('disconnect recovery reads every row of a millisecond that a history page boundary splits', async () => {
  for (const threadId of [null, 'thread']) {
    const history = disconnectHistory(
      [...Array.from({ length: 20 }, (_, index) => 1_001 + index), ...Array(10).fill(1_021)], threadId)
    assert.deepEqual(await recoverDisconnectWindow(history.client, [history.target], 1_000, 2_000, history.ingest),
      { complete: true, recovered: 30, warning: null })
    assert.deepEqual(history.ingested, Array.from({ length: 30 }, (_, index) => `row-${index + 1}`))
    // The second page starts at the boundary's millisecond again.
    assert.deepEqual(history.wireReads, [999, 1_020])
  }
})

test('disconnect recovery reads the whole millisecond it reconnected in, and nothing after it', async () => {
  const history = disconnectHistory([...Array.from({ length: 20 }, (_, index) => 1_001 + index),
    ...Array(10).fill(2_000), ...Array(5).fill(2_001)])
  assert.deepEqual(await recoverDisconnectWindow(history.client, [history.target], 1_000, 2_000, history.ingest),
    { complete: true, recovered: 30, warning: null })
  assert.deepEqual(history.ingested, Array.from({ length: 30 }, (_, index) => `row-${index + 1}`))
  assert.deepEqual(history.wireReads, [999, 1_999])
})

// A millisecond holding a whole wire page cannot be passed by any time cursor: the recovery fails closed, reported
// incomplete, rather than skip the rest of it.
test('disconnect recovery fails closed on a millisecond that fills a whole history page', async () => {
  const history = disconnectHistory(Array(30).fill(1_500))
  const result = await recoverDisconnectWindow(history.client, [history.target], 1_000, 2_000, history.ingest)
  assert.equal(result.complete, false)
  assert.equal(result.recovered, 25)
  assert.match(result.warning, /could not advance 1 configured target cursor\(s\); messages may have been missed/)
  assert.equal(new Set(history.ingested).size, 25)
  assert.deepEqual(history.wireReads, [999, 1_499])
})

test('disconnect recovery does not warn for full pages wholly after its observed window', async () => {
  const target = { scopeId: 'server', conversationId: 'text', threadId: null,
    conversationKind: 'group', routingMode: 'single', channelMode: 'text' }
  let reads = 0
  const result = await recoverDisconnectWindow({
    fetchMessages: async (_scope, _conversation, { limit }) => {
      reads++
      return Array.from({ length: limit }, (_, index) => ({
        messageId: `later-${index}`, createdAt: new Date(2_001 + index),
      }))
    },
  }, [target], 1_000, 2_000, () => true)
  assert.deepEqual(result, { complete: true, recovered: 0, warning: null })
  assert.equal(reads, 1)
})

test('disconnect recovery ignores forum parents and voice targets without false warnings', async () => {
  let reads = 0
  const base = { scopeId: 'server', threadId: null, conversationKind: 'group' }
  const result = await recoverDisconnectWindow({
    fetchMessages: async () => { reads++; return [] },
  }, [
    { ...base, conversationId: 'forum', routingMode: 'subconversation',
      channelMode: 'text' },
    { ...base, conversationId: 'voice', routingMode: 'single',
      channelMode: 'voice' },
  ], 1_000, 3_600_002_000, () => true)
  assert.deepEqual(result, { complete: true, recovered: 0, warning: null })
  assert.equal(reads, 0)
})

test('reconnect recovery stays cold until an in-process disconnect and emits its owned result', async () => {
  let historyReads = 0
  const events = []
  const target = { scopeId: null, conversationId: 'dm', threadId: null,
    conversationKind: 'direct', routingMode: 'single', channelMode: 'text' }
  const runtime = createBindingRuntime({
    fetchChannels: async () => [],
    fetchMessages: async () => { historyReads++; return [] },
  }, { now: () => 2_000, emitEvent: (event) => events.push(event) })
  runtime.configure({ type: 'binding_targets', targets: [target] })
  runtime.initialReady()
  await runtime.settled()
  runtime.reconnected(2_000)
  await runtime.settled()
  assert.equal(historyReads, 0)
  assert.deepEqual(events, [])
  runtime.disconnected(1_000)
  runtime.reconnected(2_000)
  await runtime.settled()
  assert.equal(historyReads, 1)
  assert.deepEqual(events, [{ type: 'disconnect_recovery', complete: true,
    recoveredCount: 0, warning: null }])
})

test('wire replay skips only a fresh disconnect gap and preserves older merged recovery', async () => {
  let reads = 0
  const target = { scopeId: null, conversationId: 'dm', threadId: null,
    conversationKind: 'direct', routingMode: 'single', channelMode: 'text' }
  const runtime = createBindingRuntime({ fetchChannels: async () => [],
    fetchMessages: async () => { reads++; return [] },
  }, { emitEvent: () => {}, now: () => 3_000 })
  runtime.configure({ type: 'binding_targets', targets: [target] })
  runtime.initialReady()
  await runtime.settled()
  runtime.disconnected(1_000)
  runtime.reconnected(2_000, true)
  await runtime.settled()
  assert.equal(reads, 0)
  runtime.disconnected(2_100)
  runtime.disconnected(2_200)
  runtime.reconnected(3_000, true)
  await runtime.settled()
  assert.equal(reads, 1)
  runtime.stop()
})

test('rapid reconnect flaps keep one in-flight read and one merged pending window', async () => {
  let releaseFirst
  const firstGate = new Promise((resolve) => { releaseFirst = resolve })
  let reads = 0
  let activeReads = 0
  let maximumActiveReads = 0
  const afters = []
  const ingested = []
  const events = []
  const errors = []
  const target = { scopeId: null, conversationId: 'dm', threadId: null,
    conversationKind: 'direct', routingMode: 'single', channelMode: 'text' }
  const runtime = createBindingRuntime({
    fetchChannels: async () => [],
    fetchMessages: async (_scope, _conversation, { after }) => {
      reads++
      afters.push(after.getTime())
      activeReads++
      maximumActiveReads = Math.max(maximumActiveReads, activeReads)
      if (reads === 1) await firstGate
      activeReads--
      return reads === 1
        ? [{ messageId: 'superseded', createdAt: new Date(1_500) }]
        : [
          { messageId: 'first-window', createdAt: new Date(1_500) },
          { messageId: 'latest-window', createdAt: new Date(5_500) },
        ]
    },
  }, { emitEvent: (event) => events.push(event),
    emitError: (error) => errors.push(error),
    ingest: (message) => { ingested.push(message.messageId); return true } })
  runtime.configure({ type: 'binding_targets', targets: [target] })
  runtime.initialReady()
  await runtime.settled()

  runtime.disconnected(1_000)
  runtime.reconnected(2_000)
  runtime.disconnected(3_000)
  runtime.reconnected(4_000)
  runtime.disconnected(5_000)
  runtime.reconnected(6_000)
  await new Promise((resolve) => setImmediate(resolve))
  assert.equal(reads, 1)
  assert.equal(activeReads, 1)
  releaseFirst()
  await runtime.settled()
  assert.equal(reads, 2)
  assert.equal(maximumActiveReads, 1)
  assert.deepEqual(afters, [999, 999])
  assert.deepEqual(ingested, ['first-window', 'latest-window'])
  assert.deepEqual(events, [{ type: 'disconnect_recovery', complete: true,
    recoveredCount: 2, warning: null }])
  assert.deepEqual(errors, [])
})

test('identical binding configuration does not invalidate in-flight recovery', async () => {
  let releaseRead
  const gate = new Promise((resolve) => { releaseRead = resolve })
  let reads = 0
  const ingested = []
  const events = []
  const target = { scopeId: null, conversationId: 'dm', threadId: null,
    conversationKind: 'direct', routingMode: 'single', channelMode: 'text' }
  const command = { type: 'binding_targets', targets: [target] }
  const runtime = createBindingRuntime({
    fetchMessages: async () => {
      reads++
      await gate
      return [{ messageId: 'kept', createdAt: new Date(1_500) }]
    },
  }, { emitEvent: (event) => events.push(event),
    ingest: (message) => { ingested.push(message.messageId); return true } })
  runtime.configure(command)
  runtime.initialReady()
  await runtime.settled()
  runtime.disconnected(1_000)
  runtime.reconnected(2_000)
  await new Promise((resolve) => setImmediate(resolve))
  assert.equal(runtime.configure(command), false)
  releaseRead()
  await runtime.settled()
  assert.equal(reads, 1)
  assert.deepEqual(ingested, ['kept'])
  assert.deepEqual(events, [{ type: 'disconnect_recovery', complete: true,
    recoveredCount: 1, warning: null }])
})

test('changed binding configuration retries one recovery window with only the latest targets', async () => {
  let releaseFirst
  const firstGate = new Promise((resolve) => { releaseFirst = resolve })
  const reads = []
  const ingested = []
  const events = []
  const target = (conversationId) => ({
    scopeId: null, conversationId, threadId: null,
    conversationKind: 'direct', routingMode: 'single', channelMode: 'text',
  })
  const runtime = createBindingRuntime({
    fetchMessages: async (_scope, conversationId) => {
      reads.push(conversationId)
      if (reads.length === 1) await firstGate
      return [{ messageId: `row-${conversationId}`, createdAt: new Date(1_500) }]
    },
  }, { emitEvent: (event) => events.push(event),
    ingest: (message) => { ingested.push(message.messageId); return true } })
  runtime.configure({ type: 'binding_targets', targets: [target('old')] })
  runtime.initialReady()
  await runtime.settled()
  runtime.disconnected(1_000)
  runtime.reconnected(2_000)
  await new Promise((resolve) => setImmediate(resolve))
  assert.equal(runtime.configure({
    type: 'binding_targets', targets: [target('intermediate')],
  }), true)
  const latest = { type: 'binding_targets', targets: [target('latest')] }
  assert.equal(runtime.configure(latest), true)
  assert.equal(runtime.configure(latest), false)
  releaseFirst()
  await runtime.settled()
  assert.deepEqual(reads, ['old', 'latest'])
  assert.deepEqual(ingested, ['row-latest'])
  assert.deepEqual(events, [{ type: 'disconnect_recovery', complete: true,
    recoveredCount: 1, warning: null }])
})

test('stopping invalidates an in-flight recovery and clears pending work', async () => {
  let releaseRead
  const gate = new Promise((resolve) => { releaseRead = resolve })
  let reads = 0
  const events = []
  const target = { scopeId: null, conversationId: 'dm', threadId: null,
    conversationKind: 'direct', routingMode: 'single', channelMode: 'text' }
  const runtime = createBindingRuntime({
    fetchChannels: async () => [],
    fetchMessages: async () => { reads++; await gate; return [] },
  }, { emitEvent: (event) => events.push(event) })
  runtime.configure({ type: 'binding_targets', targets: [target] })
  runtime.initialReady()
  await runtime.settled()
  runtime.disconnected(1_000)
  runtime.reconnected(2_000)
  await new Promise((resolve) => setImmediate(resolve))
  runtime.disconnected(3_000)
  runtime.reconnected(4_000)
  runtime.stop()
  releaseRead()
  await runtime.settled()
  assert.equal(reads, 1)
  assert.deepEqual(events, [])
})

test('disconnect recovery emits one strict incomplete result without a generic error', async () => {
  const events = []
  const errors = []
  let reads = 0
  const target = { scopeId: 'server', conversationId: 'busy', threadId: null,
    conversationKind: 'group', routingMode: 'single', channelMode: 'text' }
  const runtime = createBindingRuntime({
    fetchChannels: async () => [{ id: 'busy', type: ChannelType.TEXT }],
    fetchMessages: async (_scope, _conversation, { after, limit }) => {
      reads++
      return Array.from({ length: limit }, (_, index) => ({
        messageId: `${reads}-${index}`,
        createdAt: new Date(after.getTime() + index + 1),
      }))
    },
  }, { emitEvent: (event) => events.push(event),
    emitError: (error) => errors.push(error), ingest: () => true })
  runtime.configure({ type: 'binding_targets', targets: [target] })
  runtime.permissionVerdict('server')
  runtime.initialReady()
  await runtime.settled()
  events.length = 0
  runtime.disconnected(1_000)
  runtime.reconnected(100_000)
  await runtime.settled()
  assert.equal(reads, 40)
  assert.equal(events.length, 2)
  assert.equal(events[0].type, 'binding_visibility')
  assert.deepEqual(events[1], {
    type: 'disconnect_recovery', complete: false, recoveredCount: 1_000,
    warning: events[1].warning,
  })
  assert.match(events[1].warning, /account-wide limit/)
  assert.deepEqual(errors, [])
})

test('transport-ready reporting does not await asynchronous recovery work', () => {
  const calls = []
  const never = new Promise(() => {})
  resumeBindingAfterReconnect({
    reconnected: () => { calls.push('recovery-scheduled'); return never },
  }, (event) => calls.push(`${event.type}:${event.status}`))
  assert.deepEqual(calls, ['recovery-scheduled', 'lifecycle:ready'])
  assert.equal(resumeBindingAfterReconnect({ reconnected: () => false },
    () => { throw new Error('pre-initial reconnect reported ready') }), false)
})

test('forum polling is inert before ready and quiesces across a stale disconnect poll', async () => {
  const clock = fakeTimers()
  let releaseFirst
  const firstGate = new Promise((resolve) => { releaseFirst = resolve })
  let calls = 0
  let accepted = 0
  const runtime = createForumPollingRuntime(async (isCurrent) => {
    calls++
    if (calls === 1) await firstGate
    if (isCurrent()) accepted++
  }, () => true, { intervalMs: 10_000,
    setTimer: clock.setTimer, clearTimer: clock.clearTimer })
  runtime.configurationChanged()
  assert.deepEqual(clock.active(), [])
  assert.equal(runtime.initialReady(), true)
  assert.deepEqual(clock.active().map((timer) => timer.delay), [0])
  clock.fire()
  await new Promise((resolve) => setImmediate(resolve))
  assert.equal(calls, 1)
  assert.equal(runtime.disconnected(), true)
  assert.equal(runtime.reconnected(), true)
  releaseFirst()
  await runtime.settled()
  assert.equal(accepted, 0)
  assert.deepEqual(clock.active().map((timer) => timer.delay), [0])
  clock.fire()
  await runtime.settled()
  assert.equal(calls, 2)
  assert.equal(accepted, 1)
  assert.deepEqual(clock.active().map((timer) => timer.delay), [10_000])
  runtime.stop()
  assert.deepEqual(clock.active(), [])
})

test('forum configuration replacement cannot strand or accept an old in-flight poll', async () => {
  const clock = fakeTimers()
  let releaseFirst
  const firstGate = new Promise((resolve) => { releaseFirst = resolve })
  let calls = 0
  const accepted = []
  const runtime = createForumPollingRuntime(async (isCurrent) => {
    const call = ++calls
    if (call === 1) await firstGate
    if (isCurrent()) accepted.push(call)
  }, () => true, { setTimer: clock.setTimer, clearTimer: clock.clearTimer })
  runtime.initialReady()
  clock.fire()
  await new Promise((resolve) => setImmediate(resolve))
  runtime.configurationChanged()
  releaseFirst()
  await runtime.settled()
  assert.deepEqual(accepted, [])
  assert.deepEqual(clock.active().map((timer) => timer.delay), [0])
  clock.fire()
  await runtime.settled()
  assert.deepEqual(accepted, [2])
  runtime.stop()
})

test('forum polling advances only through history rows actually observed', () => {
  const previous = Date.parse('2026-09-01T00:00:00Z')
  const first = { messageId: 'first', createdAt: new Date(previous + 1) }
  const second = { messageId: 'second', createdAt: new Date(previous + 2) }
  const tied = { messageId: 'tied', createdAt: new Date(previous + 2) }
  const batch = historyRecoveryBatch([
    { messageId: 'old', createdAt: new Date(previous) },
    first,
    { messageId: 'invalid', createdAt: null },
    { messageId: '', createdAt: new Date(previous + 2) },
    second,
  ], historyCursor(previous))
  assert.deepEqual(batch.messages, [first, second])
  // The cursor names the rows read at its millisecond, which more rows may share.
  assert.deepEqual(batch.cursor, { at: previous + 2, seen: new Set(['second']) })
  // The next page starts at that millisecond again: only its unread rows are new.
  const next = historyRecoveryBatch([second, tied], batch.cursor)
  assert.deepEqual(next.messages, [tied])
  assert.deepEqual(next.cursor, { at: previous + 2, seen: new Set(['second', 'tied']) })
  assert.deepEqual(batch.cursor.seen, new Set(['second']))
  assert.deepEqual(historyRecoveryBatch([], historyCursor(previous)),
    { messages: [], cursor: historyCursor(previous) })
  assert.equal(forumPostActivityAt({ lastActiveAt: null,
    createdAt: new Date(previous + 3) }), previous + 3)
  assert.equal(forumPostActivityAt({ lastActiveAt: null, createdAt: null }), null)
})

test('forum polling reconstructs the starter row exposed only by post metadata', async () => {
  const actions = []
  const mentionedUser = '123e4567-e89b-42d3-a456-426614174000'
  const fileId = '223e4567-e89b-42d3-a456-426614174000'
  const starter = forumStarterMessage({
    postId: 'post', serverId: 'server', forumChannelId: 'forum',
    starterMessageId: 'starter',
    starterContent: `First post <@${mentionedUser}> [file:${fileId}:brief.pdf]`,
    authorId: 'author', authorName: 'Author',
    createdAt: new Date('2026-09-02T12:00:00Z'),
  }, {
    user: { id: mentionedUser },
    reactToStarter: (...args) => { actions.push(args) },
  })
  assert.equal(starter.channelId, 'post')
  assert.equal(starter.postId, 'post')
  assert.equal(starter.forumChannelId, 'forum')
  assert.equal(starter.starter, true)
  const inbound = inboundEnvelope(starter, 'group')
  assert.equal(inbound.content, `First post <@${mentionedUser}>`)
  assert.deepEqual(inbound.mentions, [{ kind: 'user',
    nativeId: mentionedUser.replaceAll('-', '') }])
  assert.equal(inbound.attachments[0].nativeId, fileId)
  assert.equal(starter.mentionsMe, true)
  await starter.react('emoji')
  await starter.unreact('emoji')
  assert.deepEqual(actions, [
    ['server', 'forum', 'post', 'emoji', true],
    ['server', 'forum', 'post', 'emoji', false],
  ])
  assert.equal(forumStarterMessage({ starterMessageId: null }), null)
  assert.throws(() => forumStarterMessage({
    postId: 'post', serverId: 'server', forumChannelId: 'forum',
    starterMessageId: 'starter', starterContent: 'First post', authorId: '',
  }), /invalid forum starter/)
})

test('forum polling pages every recent activity row and stops at its recovery floor', async () => {
  const calls = []
  const floor = Date.parse('2026-09-02T10:00:00Z')
  const recentTail = new Date('2026-09-02T11:00:00Z')
  const oldPinned = { postId: 'pinned', pinned: true,
    lastActiveAt: new Date('2020-01-01T00:00:00Z') }
  const activeClient = {
    fetchForumPosts: async (_serverId, _forumId, options) => {
      calls.push(options)
      return calls.length === 1
        ? { posts: [oldPinned, { postId: 'recent', pinned: false,
          lastActiveAt: recentTail }], hasMore: true }
        : { posts: [{ postId: 'old', pinned: false,
          lastActiveAt: new Date('2026-09-02T09:00:00Z') }], hasMore: true }
    },
  }
  const posts = await fetchForumRecoveryPosts(
    activeClient, 'server', 'forum', floor)
  assert.deepEqual(posts.map((post) => post.postId), ['pinned', 'recent', 'old'])
  assert.equal(calls.length, 2)
  assert.equal(calls[1].before.getTime(), recentTail.getTime() + 1)
  calls.length = 0
  const firstPageOnly = await fetchForumRecoveryPosts(activeClient, 'server', 'forum')
  assert.equal(firstPageOnly.length, 2)
  await assert.rejects(() => fetchForumRecoveryPosts({
    fetchForumPosts: async () => ({ posts: [{ postId: 'recent', pinned: false,
      lastActiveAt: recentTail }], hasMore: true }),
  }, 'server', 'forum', floor, 1), /bounded page limit/)
})

test('forum activity recovery pages post metadata without an unbounded scan', async () => {
  const calls = []
  const firstTail = new Date('2026-09-02T11:00:00Z')
  const wanted = { postId: 'wanted', lastActiveAt: new Date('2026-09-02T10:00:00Z') }
  const activeClient = {
    fetchForumPosts: async (_serverId, _forumId, options) => {
      calls.push(options)
      return calls.length === 1
        ? { posts: [{ postId: 'newer', lastActiveAt: firstTail }], hasMore: true }
        : { posts: [wanted], hasMore: false }
    },
  }
  assert.equal(await findForumPost(activeClient, 'server', 'forum', 'wanted'), wanted)
  assert.equal(calls.length, 2)
  assert.equal(calls[0].before, undefined)
  assert.equal(calls[1].before.getTime(), firstTail.getTime() + 1)
  await assert.rejects(() => findForumPost({
    fetchForumPosts: async () => ({
      posts: [{ postId: 'other', lastActiveAt: firstTail }], hasMore: true,
    }),
  }, 'server', 'forum', 'wanted', 1), /bounded page limit/)
})

test('Cloak discovery rejects provider pages larger than the requested bound', async () => {
  const threads = Array.from({ length: 51 }, (_, index) => ({
    threadId: `thread-${index}`, serverId: 'server', parentChannelId: 'parent',
  }))
  const posts = Array.from({ length: 51 }, (_, index) => ({
    postId: `post-${index}`, lastActiveAt: new Date(100 - index),
  }))
  await assert.rejects(() => findThread({
    fetchThreads: async () => ({ threads, hasMore: false }),
  }, 'server', 'parent', 'wanted'), /invalid thread page/)
  await assert.rejects(() => inspectBindingScope({
    fetchChannels: async () => [{ id: 'parent', type: ChannelType.TEXT }],
    fetchThreads: async () => ({ threads, hasMore: false }),
  }, 'server', [{ scopeId: 'server', conversationId: 'parent',
    threadId: 'wanted', conversationKind: 'group', routingMode: 'single',
    channelMode: 'text' }]), /invalid thread page/)
  await assert.rejects(() => fetchForumRecoveryPosts({
    fetchForumPosts: async () => ({ posts, hasMore: false }),
  }, 'server', 'forum', 0), /invalid forum-post page/)
  await assert.rejects(() => findForumPost({
    fetchForumPosts: async () => ({ posts, hasMore: false }),
  }, 'server', 'forum', 'wanted'), /invalid forum-post page/)
})

test('forum recovery compacts cursors outside the overlap without replaying old posts', () => {
  const target = {
    scanFloor: 100,
    postCursors: new Map([
      ['stale', historyCursor(90)], ['lagging-active', historyCursor(90)], ['future', historyCursor(130)],
    ]),
    starterIds: new Set(['stale', 'lagging-active', 'future', 'orphan']),
  }
  compactForumRecoveryState(target, [
    { postId: 'lagging-active', lastActiveAt: new Date(120) },
    { postId: 'old-page-boundary', lastActiveAt: new Date(80) },
  ], 110)
  assert.equal(target.scanFloor, 110)
  assert.equal(target.postCursors.has('stale'), false)
  assert.equal(target.starterIds.has('stale'), false)
  assert.equal(target.starterIds.has('orphan'), false)
  assert.deepEqual(target.postCursors.get('lagging-active'), historyCursor(90))
  assert.deepEqual(target.postCursors.get('future'), historyCursor(130))
  assert.equal(target.postCursors.get('reactivated')?.at ?? target.scanFloor, 110)
  assert.throws(() => compactForumRecoveryState({}, [], 110), /Invalid Cloak/)
})

// A forum whose posts are listed newest first, its history read through sdkHistory. `times` gives each post's
// message times; by default one millisecond apart from `start`.
function recoveryForum(posts) {
  const histories = new Map(posts.map(({ postId, start, count, times }) => [postId,
    (times ?? Array.from({ length: count }, (_, index) => start + index)).map((at, index) => ({
      messageId: `${postId}-${index + 1}`, createdAt: new Date(at),
    }))]))
  const wireReads = []
  return {
    wireReads,
    fetchForumPosts: async () => ({
      posts: posts.map(({ postId, start, count, times, ...rest }) => ({
        postId, lastActiveAt: new Date(times?.at(-1) ?? start + count - 1), ...rest,
      })),
      hasMore: false,
    }),
    fetchMessages: sdkHistory((options) => histories.get(options.postId), wireReads),
  }
}

function recoveryTarget() {
  return { scopeId: 'server', conversationId: 'forum', scanFloor: 0,
    postCursors: new Map(), starterIds: new Set() }
}

function recoveryOptions(maximumHistoryPages) {
  const ingested = []
  const drops = []
  return { ingested, drops, alreadySeen: (messageId) => ingested.includes(messageId),
    ingest: (message) => { ingested.push(message.messageId); return true },
    dropped: (reason, messageId) => drops.push({ reason: reason.dropReason, messageId }), maximumHistoryPages }
}

test('forum recovery past a post\'s page bound keeps the cursor reached and finishes on later polls', async () => {
  const client = recoveryForum([
    { postId: 'big', start: 1001, count: 120 },
    { postId: 'small', start: 501, count: 3 },
  ])
  const target = recoveryTarget()
  const options = recoveryOptions(2)
  const { ingested } = options
  const pollStartedAt = 1_000_000
  // The first poll reads the big post's first two pages (25 rows, then 24 after the one at the
  // page boundary's millisecond) and still recovers the older post.
  assert.deepEqual(await recoverForumTarget(client, target, pollStartedAt, options),
    { postCount: 2, recovered: 52 })
  assert.deepEqual(target.postCursors.get('big'), { at: 1049, seen: new Set(['big-49']) })
  // The floor may not pass the unfinished post's unread rows, or the next listing would skip it.
  assert.equal(target.scanFloor, 1048)
  assert.deepEqual(await recoverForumTarget(client, target, pollStartedAt + 2_000, options),
    { postCount: 2, recovered: 48 })
  assert.equal(target.scanFloor, 1096)
  assert.deepEqual(await recoverForumTarget(client, target, pollStartedAt + 4_000, options),
    { postCount: 2, recovered: 23 })
  // Finished: the target's floor covers the post again.
  assert.equal(target.postCursors.has('big'), false)
  assert.equal(target.scanFloor, pollStartedAt + 4_000 - 60_000)
  assert.deepEqual(await recoverForumTarget(client, target, pollStartedAt + 6_000, options),
    { postCount: 2, recovered: 0 })
  // Every message once, each post's in order.
  assert.deepEqual(ingested.filter((id) => id.startsWith('big-')),
    Array.from({ length: 120 }, (_, index) => `big-${index + 1}`))
  assert.deepEqual(ingested.filter((id) => id.startsWith('small-')), ['small-1', 'small-2', 'small-3'])
})

// Cloak's history cursor is a millisecond, and rows can share one. Ten rows of one millisecond straddle the first
// 25-row wire page: the rest of them must still be read, once.
const tiedHistory = [...Array.from({ length: 20 }, (_, index) => 1001 + index), ...Array(10).fill(1021)]
test('forum recovery reads every row of a millisecond that a history page boundary splits', async () => {
  const client = recoveryForum([{ postId: 'post', times: tiedHistory }])
  const target = recoveryTarget()
  const options = recoveryOptions(10)
  assert.deepEqual(await recoverForumTarget(client, target, 1_000_000, options), { postCount: 1, recovered: 30 })
  assert.deepEqual(options.ingested, Array.from({ length: 30 }, (_, index) => `post-${index + 1}`))
  // The second page starts at the boundary's millisecond again.
  assert.deepEqual(client.wireReads, [0, 1020])
  assert.equal(target.scanFloor, 1_000_000 - 60_000)
  assert.deepEqual(await recoverForumTarget(client, target, 1_002_000, options), { postCount: 1, recovered: 0 })
  assert.equal(options.ingested.length, 30)
})

test('forum recovery that stops inside a millisecond finishes it on the next poll', async () => {
  const client = recoveryForum([{ postId: 'post', times: tiedHistory }])
  const target = recoveryTarget()
  const options = recoveryOptions(1)
  assert.deepEqual(await recoverForumTarget(client, target, 1_000_000, options), { postCount: 1, recovered: 25 })
  assert.deepEqual(target.postCursors.get('post'),
    { at: 1021, seen: new Set(['post-21', 'post-22', 'post-23', 'post-24', 'post-25']) })
  // The post's newest activity is that millisecond: it is still listed and read.
  assert.equal(target.scanFloor, 1020)
  assert.deepEqual(await recoverForumTarget(client, target, 1_002_000, options), { postCount: 1, recovered: 5 })
  assert.deepEqual(options.ingested, Array.from({ length: 30 }, (_, index) => `post-${index + 1}`))
  assert.deepEqual(await recoverForumTarget(client, target, 1_004_000, options), { postCount: 1, recovered: 0 })
})

// A millisecond holding a whole wire page cannot be passed by any time cursor: fail closed, as for a cursor that does
// not advance, rather than skip its rest.
test('forum recovery fails closed on a millisecond that fills a whole history page', async () => {
  const client = recoveryForum([{ postId: 'post', times: Array(30).fill(1001) }])
  const target = recoveryTarget()
  const options = recoveryOptions(10)
  await assert.rejects(() => recoverForumTarget(client, target, 1_000_000, options), /did not advance its cursor/)
  assert.equal(target.scanFloor, 0)
})

test('forum recovery still fails the forum closed on transient errors', async () => {
  const options = { alreadySeen: () => false, ingest: () => true, maximumHistoryPages: 2,
    dropped: () => assert.fail('a transient error is not a dropped message') }
  const failures = [
    [{ ...recoveryForum([{ postId: 'post', start: 10, count: 1 }]),
      fetchMessages: async () => null }, /invalid forum history/],
    [{ ...recoveryForum([{ postId: 'post', start: 10, count: 1 }]),
      fetchMessages: async () => Array.from({ length: 25 }, (_, index) => ({
        messageId: `stale-${index}`, createdAt: new Date(0) })) }, /did not advance its cursor/],
    [{ ...recoveryForum([{ postId: 'post', start: 10, count: 1 }]),
      fetchMessages: async () => Array.from({ length: 26 }, (_, index) => ({
        messageId: `extra-${index}`, createdAt: new Date(20 + index) })) }, /invalid forum history/],
    [{ ...recoveryForum([{ postId: 'post', start: 10, count: 1 }]),
      fetchMessages: async () => { throw new Error('network down') } }, /network down/],
    [{ ...recoveryForum([{ postId: 'post', start: 10, count: 1 }]),
      fetchForumPosts: async () => { throw new Error('listing down') } }, /listing down/],
  ]
  for (const [client, error] of failures) {
    const target = recoveryTarget()
    await assert.rejects(() => recoverForumTarget(client, target, 1_000_000, options), error)
    assert.equal(target.scanFloor, 0)
  }
})

// channels-r3 recommendation 2 (owner decision 2026-11-07): one malformed starter is dropped, as live ingestion drops
// an invalid message, instead of failing the whole forum's recovery on every poll.
test('forum recovery drops a malformed starter once and still recovers its history and the other posts', async () => {
  const starterFields = { serverId: 'server', forumChannelId: 'forum', authorId: 'author', starterContent: 'hello' }
  const client = recoveryForum([
    { postId: 'bad', start: 1_000_101, count: 2, ...starterFields, starterMessageId: 'bad-starter', authorId: '',
      createdAt: new Date(1_000_100) },
    { postId: 'good', start: 1_000_001, count: 2, ...starterFields, starterMessageId: 'good-starter',
      createdAt: new Date(1_000_000) },
  ])
  const target = recoveryTarget()
  const options = recoveryOptions(10)
  // Both posts stay inside the overlap window, so compaction keeps their per-post state.
  const pollStartedAt = 1_030_000
  assert.deepEqual(await recoverForumTarget(client, target, pollStartedAt, options), { postCount: 2, recovered: 5 })
  assert.deepEqual(options.drops, [{ reason: 'invalid_inbound', messageId: 'bad-starter' }])
  assert.deepEqual(options.ingested, ['bad-1', 'bad-2', 'good-starter', 'good-1', 'good-2'])
  assert.ok(target.starterIds.has('bad'), 'the malformed starter is marked seen')
  // The pass completed, so the forum's floor advanced.
  assert.equal(target.scanFloor, pollStartedAt - 60_000)
  assert.deepEqual(await recoverForumTarget(client, target, pollStartedAt + 2_000, options), { postCount: 2, recovered: 0 })
  assert.equal(options.drops.length, 1, 'a malformed starter is dropped once')
})

test('forum recovery does not drop again a malformed starter an earlier pass already covered', async () => {
  const client = recoveryForum([{ postId: 'bad', start: 2001, count: 1, serverId: 'server', forumChannelId: 'forum',
    authorId: '', starterContent: 'hello', starterMessageId: 'bad-starter', createdAt: new Date(2000) }])
  // Per-post state compacted away after an earlier pass: the floor is past the starter.
  const target = { ...recoveryTarget(), scanFloor: 2000 }
  const options = recoveryOptions(10)
  assert.deepEqual(await recoverForumTarget(client, target, 1_000_000, options), { postCount: 1, recovered: 1 })
  assert.deepEqual(options.drops, [])
})

test('activity history recovery scopes thread and forum-post targets to their parents', () => {
  const threaded = activityHistoryOptions({
    occurredAt: '2026-09-01T00:00:00Z', threadId: 'post', groupId: 'group',
  })
  assert.equal(threaded.threadId, 'post')
  assert.equal(threaded.groupId, 'group')
  assert.equal(threaded.limit, 100)
  assert.equal(threaded.around.toISOString(), '2026-09-01T00:00:00.000Z')
  const post = activityHistoryOptions({
    occurredAt: null, threadId: 'post', groupId: null,
  }, 'post')
  assert.deepEqual(post, { limit: 100, postId: 'post' })
  assert.equal('threadId' in activityHistoryOptions({
    occurredAt: null, threadId: null, groupId: null,
  }), false)
})

test('voice control validates exact targets and exposes no media credentials', () => {
  assert.equal(validateVoiceCommand({
    type: 'voice_join', operationId: 'operation', scopeId: 'server',
    conversationId: 'voice-channel',
  }).conversationId, 'voice-channel')
  assert.throws(() => validateVoiceCommand({
    type: 'voice_join', operationId: 'operation', scopeId: 'server',
  }), /voice target/)
  // A leave names its room.
  assert.equal(validateVoiceCommand({
    type: 'voice_leave', operationId: 'operation', scopeId: 'server', conversationId: 'voice-channel',
  }).conversationId, 'voice-channel')
  for (const target of [{}, { scopeId: 'server' }, { conversationId: 'voice-channel' },
    { scopeId: 'server', conversationId: 'voice-channel', audioPath: '/tmp/media/a.wav' }])
    assert.throws(() => validateVoiceCommand({ type: 'voice_leave', operationId: 'operation', ...target }), /voice target/)
  assert.throws(() => validateVoiceCommand({
    type: 'voice_status', operationId: 'operation', scopeId: 'server',
  }), /Unexpected/)
  assert.equal(validateVoiceCommand({
    type: 'voice_play', operationId: 'operation', audioPath: '/tmp/media/a.wav',
    scopeId: 'server', conversationId: 'voice-channel',
  }).audioPath, '/tmp/media/a.wav')
  assert.throws(() => validateVoiceCommand({
    type: 'voice_play', operationId: 'operation', audioPath: '/tmp/media/a.wav',
  }), /playback command/)
  const session = voiceSessionEnvelope({
    voiceConnection: () => ({
      serverId: 'server', channelId: 'voice-channel', groupId: 'group',
      token: 'must-not-escape', url: 'wss://media.example',
      joinedAt: new Date('2026-08-31T00:00:00Z'),
    }),
    voiceRoster: () => [{
      userId: 'speaker', muted: false, deafened: false,
      serverMuted: false, serverDeafened: false, reconnecting: false,
    }],
  })
  assert.equal(session.status, 'connected')
  assert.equal(session.participants[0].nativeUserId, 'speaker')
  assert.equal('token' in session, false)
  assert.equal('url' in session, false)
  assert.equal(JSON.stringify(session).includes('must-not-escape'), false)
  assert.throws(() => voiceSessionEnvelope({
    voiceConnection: () => ({
      serverId: 'server', channelId: 'voice-channel', joinedAt: new Date(),
    }),
    voiceRoster: () => Array.from({ length: 10_001 }, () => ({ })),
  }), /participant limit/)
  assert.throws(() => voiceSessionEnvelope({
    voiceConnection: () => ({
      serverId: 'server', channelId: 'voice-channel', joinedAt: new Date(),
    }),
    voiceRoster: () => [{
      userId: 'speaker', muted: false, deafened: false,
      serverMuted: false, serverDeafened: false,
    }],
  }), /invalid voice participant/)
  const flags = {
    muted: false, deafened: false, serverMuted: false,
    serverDeafened: false, reconnecting: false,
  }
  assert.throws(() => voiceSessionEnvelope({
    voiceConnection: () => ({
      serverId: 'server', channelId: 'voice-channel', joinedAt: new Date(),
    }),
    voiceRoster: () => Array.from({ length: 10_000 }, (_, index) => ({
      userId: `${String(index).padStart(5, '0')}${'"'.repeat(495)}`, ...flags,
    })),
  }), /voice roster exceeds the Harness output limit/)
})

test('voice status accepts only an explicit boolean roster policy', () => {
  for (const refreshRoster of [false, true])
    assert.equal(validateVoiceCommand({
      type: 'voice_status', operationId: 'operation', refreshRoster,
    }).refreshRoster, refreshRoster)
  assert.equal(validateVoiceCommand({
    type: 'voice_status', operationId: 'operation',
  }).refreshRoster, undefined)
  for (const refreshRoster of [null, 0, 1, 'false', {}, []])
    assert.throws(() => validateVoiceCommand({
      type: 'voice_status', operationId: 'operation', refreshRoster,
    }), /roster refresh setting/)
  assert.throws(() => validateVoiceCommand({
    type: 'voice_leave', operationId: 'operation', scopeId: 'server', conversationId: 'voice-channel', refreshRoster: false,
  }), /roster refresh setting/)
})

test('playback readiness status completes without waiting for roster I/O', async () => {
  let releaseRoster
  const rosterGate = new Promise((resolve) => { releaseRoster = resolve })
  let refreshes = 0
  let completed = false
  let failure = null
  const status = prepareVoiceStatus({
    voiceConnection: () => ({ serverId: 'server', channelId: 'voice' }),
    refreshVoiceRoster: async () => { refreshes++; await rosterGate },
  }, { refreshRoster: false }, true, async () => assert.fail('healthy media must not reattach'))
    .then(() => { completed = true }, (reason) => { failure = reason; completed = true })
  try {
    await new Promise((resolve) => setImmediate(resolve))
    assert.equal(completed, true)
    assert.equal(failure, null)
    assert.equal(refreshes, 0)
  } finally {
    releaseRoster()
    await status
  }
})

test('public voice status retains its fresh roster wait', async () => {
  for (const command of [{}, { refreshRoster: true }]) {
    let releaseRoster
    const rosterGate = new Promise((resolve) => { releaseRoster = resolve })
    let refreshedScope = null
    let completed = false
    const status = prepareVoiceStatus({
      voiceConnection: () => ({ serverId: 'server', channelId: 'voice' }),
      refreshVoiceRoster: async (scopeId) => { refreshedScope = scopeId; await rosterGate },
    }, command, true, async () => assert.fail('healthy media must not reattach'))
      .then(() => { completed = true })
    try {
      await new Promise((resolve) => setImmediate(resolve))
      assert.equal(refreshedScope, 'server')
      assert.equal(completed, false)
      releaseRoster()
      await status
      assert.equal(completed, true)
    } finally {
      releaseRoster()
      await status
    }
  }
})

test('a full voice command backlog never refuses the bridge its own media release', async () => {
  const queue = createBoundedSerialQueue(2, 1)
  let release
  const gate = new Promise((resolve) => { release = resolve })
  const order = []
  const commands = [queue.run(async () => { order.push('play'); await gate }),
    queue.run(() => { order.push('join') })]
  await assert.rejects(queue.run(() => {}), (error) => error.retryable === true && /command queue is full/.test(error.message))
  const detach = queue.runInternal(() => { order.push('detach') })
  await assert.rejects(queue.runInternal(() => {}), (error) => error.retryable === true && /internal work queue is full/.test(error.message))
  release()
  await Promise.all([...commands, detach])
  assert.deepEqual(order, ['play', 'join', 'detach'])
  // Each bound frees as its work settles; a queue without internal admission refuses it.
  await queue.runInternal(() => { order.push('again') })
  await assert.rejects(createBoundedSerialQueue(1).runInternal(() => {}), /internal work queue is full/)
  queue.close()
  await assert.rejects(queue.runInternal(() => {}), /closed/)
})

test('playback status serializes missing-media recovery and still refreshes its roster', async () => {
  const queue = createBoundedSerialQueue(16)
  let releaseAttach
  const attachGate = new Promise((resolve) => { releaseAttach = resolve })
  const calls = []
  const connection = { serverId: 'server', channelId: 'voice' }
  const status = enqueueVoiceStatus({ refreshRoster: false }, () => false,
    (command) => prepareVoiceStatus({
      voiceConnection: () => connection,
      refreshVoiceRoster: async (scopeId) => { calls.push(['roster', scopeId]) },
    }, command, false, async (current) => {
      assert.equal(current, connection)
      calls.push(['attach'])
      await attachGate
    }), createBoundedSerialQueue(16), queue)
  const playback = queue.run(() => { calls.push(['playback']) })
  try {
    await new Promise((resolve) => setImmediate(resolve))
    assert.deepEqual(calls, [['attach']])
    releaseAttach()
    await status
    await playback
    assert.deepEqual(calls, [['attach'], ['roster', 'server'], ['playback']])
  } finally {
    releaseAttach()
    await queue.settled()
  }
})

test('queued playback status moves cold recovery onto the media queue after detach', async () => {
  const statusQueue = createBoundedSerialQueue(16)
  const mediaQueue = createBoundedSerialQueue(16)
  const readinessQueue = createBoundedSerialQueue(16)
  let releaseStatus
  let releaseMedia
  const statusGate = new Promise((resolve) => { releaseStatus = resolve })
  const mediaGate = new Promise((resolve) => { releaseMedia = resolve })
  const priorStatus = readinessQueue.run(() => statusGate)
  const membership = mediaQueue.run(() => mediaGate)
  let mediaAttached = true
  const calls = []
  const status = enqueueVoiceStatus({ refreshRoster: false }, () => mediaAttached,
    (command) => prepareVoiceStatus({
      voiceConnection: () => ({ serverId: 'server', channelId: 'voice' }),
      refreshVoiceRoster: async () => { calls.push('roster') },
    }, command, mediaAttached, async () => {
      calls.push('attach')
      mediaAttached = true
    }), statusQueue, mediaQueue, readinessQueue)
  try {
    mediaAttached = false
    releaseStatus()
    await priorStatus
    await new Promise((resolve) => setImmediate(resolve))
    assert.deepEqual(calls, [], 'cold recovery must wait for the media queue')
    releaseMedia()
    await membership
    await status
    assert.deepEqual(calls, ['attach', 'roster'])
  } finally {
    releaseStatus()
    releaseMedia()
    await statusQueue.settled()
    await mediaQueue.settled()
    await readinessQueue.settled()
  }
})

test('private playback readiness does not wait behind a public roster request', async () => {
  const statusQueue = createBoundedSerialQueue(16)
  const mediaQueue = createBoundedSerialQueue(16)
  const readinessQueue = createBoundedSerialQueue(16)
  let releaseRoster
  const rosterGate = new Promise((resolve) => { releaseRoster = resolve })
  let refreshes = 0
  let publicFinished = false
  let privateFinished = false
  const activeClient = {
    voiceConnection: () => ({ serverId: 'server', channelId: 'voice' }),
    refreshVoiceRoster: async () => { refreshes++; await rosterGate },
  }
  const handle = (command) => prepareVoiceStatus(activeClient, command, true,
    async () => assert.fail('healthy status must not attach media'))
  const publicStatus = enqueueVoiceStatus({ refreshRoster: true }, () => true,
    handle, statusQueue, mediaQueue, readinessQueue).then(() => { publicFinished = true })
  try {
    await new Promise((resolve) => setImmediate(resolve))
    assert.equal(refreshes, 1)
    const privateStatus = enqueueVoiceStatus({ refreshRoster: false }, () => true,
      handle, statusQueue, mediaQueue, readinessQueue).then(() => { privateFinished = true })
    await new Promise((resolve) => setImmediate(resolve))
    assert.equal(privateFinished, true, 'private readiness must finish before the public roster wait')
    assert.equal(publicFinished, false)
    assert.equal(refreshes, 1)
    await privateStatus
  } finally {
    releaseRoster()
    await publicStatus
    await statusQueue.settled()
    await mediaQueue.settled()
    await readinessQueue.settled()
  }
})

test('private playback readiness preserves errors and leaves later reads usable', async () => {
  const statusQueue = createBoundedSerialQueue(16)
  const mediaQueue = createBoundedSerialQueue(16)
  const readinessQueue = createBoundedSerialQueue(16)
  const primary = new Error('readiness failure')
  let calls = 0
  await assert.rejects(enqueueVoiceStatus({ refreshRoster: false }, () => true,
    async () => { calls++; throw primary }, statusQueue, mediaQueue, readinessQueue),
  (reason) => reason === primary)
  await enqueueVoiceStatus({ refreshRoster: false }, () => true,
    async () => { calls++ }, statusQueue, mediaQueue, readinessQueue)
  assert.equal(calls, 2)
  await readinessQueue.settled()
  await statusQueue.settled()
  await mediaQueue.settled()
})

test('disconnected playback status neither attaches media nor refreshes a roster', async () => {
  await prepareVoiceStatus({
    voiceConnection: () => null,
    refreshVoiceRoster: async () => assert.fail('disconnected status must not refresh'),
  }, { refreshRoster: false }, false,
  async () => assert.fail('disconnected status must not attach'))
})

test('voice configuration carries one follow user and bounded exact room targets', () => {
  const command = {
    type: 'voice_configuration', followUserId: 'ABC-DEF',
    targets: [
      { scopeId: 'server-a', conversationId: 'voice-a' },
      { scopeId: 'server-b', conversationId: 'voice-b' },
    ],
  }
  assert.equal(validateVoiceConfigurationCommand(command), command)
  assert.equal(voiceFollowTargetPresent({
    voiceRoster: () => [{ userId: 'abcdef' }],
  }, command.targets[0], command.followUserId), true)
  assert.equal(validateVoiceConfigurationCommand({
    ...command, followUserId: null,
  }).targets.length, 2)
  assert.throws(() => validateVoiceConfigurationCommand({
    ...command, targets: [command.targets[0], command.targets[0]],
  }), /Duplicate/)
  const boundedTargets = Array.from({ length: 100 }, (_, targetIndex) => ({
    scopeId: `server-${targetIndex}`,
    conversationId: `voice-${targetIndex}`,
  }))
  assert.equal(validateVoiceConfigurationCommand({
    type: 'voice_configuration', followUserId: null, targets: boundedTargets,
  }).targets.length, 100)
  assert.throws(() => validateVoiceConfigurationCommand({
    type: 'voice_configuration', followUserId: null,
    targets: [...boundedTargets, {
      scopeId: 'server-overflow', conversationId: 'voice-overflow',
    }],
  }), /voice configuration command/)
})

test('voice follower stays inert before ready and resumes one poll after reconnect', async () => {
  const clock = fakeTimers()
  let releaseFirst
  const firstGate = new Promise((resolve) => { releaseFirst = resolve })
  let refreshes = 0
  let joins = 0
  const departures = []
  const activeClient = {
    voiceConnection: () => null,
    voiceRoster: () => [{ userId: 'target-id' }],
    refreshVoiceRoster: async () => {
      refreshes++
      if (refreshes === 1) await firstGate
    },
  }
  const runtime = createVoiceRuntime(activeClient, {
    join: async () => { joins++ }, repair: async () => {},
    // A lost gateway is not a departure: a reply still waiting to start is kept.
    interrupt: (departing) => { departures.push(departing) },
    setTimer: clock.setTimer, clearTimer: clock.clearTimer,
    onError: (reason) => { throw reason },
  })
  runtime.configure({
    type: 'voice_configuration', followUserId: 'target-id',
    targets: [{ scopeId: 'server', conversationId: 'voice' }],
  })
  assert.equal(runtime.voiceJoin({ userId: 'target-id', channelId: 'voice' }), false)
  await runtime.settled()
  assert.equal(refreshes, 0)
  assert.deepEqual(clock.active(), [])
  runtime.initialReady()
  await new Promise((resolve) => setImmediate(resolve))
  assert.equal(refreshes, 1)
  runtime.disconnected()
  assert.deepEqual(departures, [false])
  assert.equal(runtime.voiceLeave({ userId: 'target-id', channelId: 'voice' }), false)
  runtime.reconnected()
  releaseFirst()
  await runtime.settled()
  assert.equal(joins, 0)
  assert.deepEqual(clock.active().map((timer) => timer.delay), [0])
  clock.fire()
  await runtime.settled()
  assert.equal(refreshes, 2)
  assert.equal(joins, 1)
  runtime.stop()
})

test('a slow voice roster refresh does not hold queued playback or start parallel polls', async () => {
  const clock = fakeTimers()
  const queue = createBoundedSerialQueue(16)
  let releaseRefresh
  const refreshGate = new Promise((resolve) => { releaseRefresh = resolve })
  let refreshes = 0
  let played = false
  const runtime = createVoiceRuntime({
    voiceConnection: () => ({ serverId: 'server', channelId: 'voice' }),
    voiceRoster: () => [{ userId: 'target-id' }],
    refreshVoiceRoster: async () => { refreshes++; await refreshGate },
  }, {
    enqueue: (operation) => queue.run(operation),
    onError: (reason) => { throw reason },
    setTimer: clock.setTimer, clearTimer: clock.clearTimer,
  })
  runtime.configure({ type: 'voice_configuration', followUserId: 'target-id',
    targets: [{ scopeId: 'server', conversationId: 'voice' }] })
  runtime.initialReady()
  try {
    await new Promise((resolve) => setImmediate(resolve))
    assert.equal(refreshes, 1)
    runtime.pollNow()
    runtime.pollNow()
    const playback = queue.run(() => { played = true })
    await new Promise((resolve) => setImmediate(resolve))
    assert.equal(played, true, 'playback must start before the roster request settles')
    assert.equal(refreshes, 1)
    releaseRefresh()
    await playback
    await runtime.settled()
    assert.deepEqual(clock.active().map((timer) => timer.delay), [0])
  } finally {
    releaseRefresh()
    runtime.stop()
    await runtime.settled()
    await queue.settled()
  }
})

test('manual leave during the first roster refresh prevents immediate refollow', async () => {
  const clock = fakeTimers()
  const queue = createBoundedSerialQueue(16)
  let connection = { serverId: 'server', channelId: 'voice' }
  let releaseRefresh
  const refreshGate = new Promise((resolve) => { releaseRefresh = resolve })
  let joins = 0
  const runtime = createVoiceRuntime({
    voiceConnection: () => connection,
    voiceRoster: () => [{ userId: 'target-id' }],
    refreshVoiceRoster: async () => { await refreshGate },
  }, {
    enqueue: (operation) => queue.run(operation),
    join: async () => { joins++ },
    onError: (reason) => { throw reason },
    setTimer: clock.setTimer, clearTimer: clock.clearTimer,
  })
  runtime.configure({ type: 'voice_configuration', followUserId: 'target-id',
    targets: [{ scopeId: 'server', conversationId: 'voice' }] })
  runtime.initialReady()
  try {
    await new Promise((resolve) => setImmediate(resolve))
    let left = false
    const manualLeave = queue.run(() => {
      runtime.manualLeave()
      connection = null
      left = true
    })
    await new Promise((resolve) => setImmediate(resolve))
    assert.equal(left, true)
    releaseRefresh()
    await manualLeave
    await runtime.settled()
    assert.equal(joins, 0)
    assert.equal(connection, null)
  } finally {
    releaseRefresh()
    runtime.stop()
    await runtime.settled()
    await queue.settled()
  }
})

test('queued roster application preserves a newer live voice leave', async () => {
  const clock = fakeTimers()
  const queue = createBoundedSerialQueue(16)
  let releasePlayback
  const playbackGate = new Promise((resolve) => { releasePlayback = resolve })
  const playback = queue.run(() => playbackGate)
  let roster = [{ userId: 'target-id' }]
  let refreshes = 0
  let joins = 0
  const runtime = createVoiceRuntime({
    voiceConnection: () => null,
    voiceRoster: () => roster,
    refreshVoiceRoster: async () => { refreshes++ },
  }, {
    enqueue: (operation) => queue.run(operation),
    join: async () => { joins++ },
    onError: (reason) => { throw reason },
    setTimer: clock.setTimer, clearTimer: clock.clearTimer,
  })
  runtime.configure({ type: 'voice_configuration', followUserId: 'target-id',
    targets: [{ scopeId: 'server', conversationId: 'voice' }] })
  runtime.initialReady()
  try {
    await new Promise((resolve) => setImmediate(resolve))
    assert.equal(refreshes, 1)
    roster = []
    assert.equal(runtime.voiceLeave({ userId: 'target-id', channelId: 'voice' }), true)
    releasePlayback()
    await playback
    await runtime.settled()
    assert.equal(joins, 0)
  } finally {
    releasePlayback()
    runtime.stop()
    await runtime.settled()
    await queue.settled()
  }
})

test('a live event in another scope preserves the current scoped roster result', async () => {
  const clock = fakeTimers()
  const queue = createBoundedSerialQueue(16)
  const rosters = new Map([['voice-a', [{ userId: 'target-id' }]], ['voice-b', []]])
  let connection = null
  let releasePlayback
  const playbackGate = new Promise((resolve) => { releasePlayback = resolve })
  const joins = []
  let leaves = 0
  const runtime = createVoiceRuntime({
    voiceConnection: () => connection,
    voiceRoster: (channelId) => rosters.get(channelId) ?? [],
    refreshVoiceRoster: async () => {},
  }, {
    enqueue: (operation) => queue.run(operation),
    join: async (target) => {
      joins.push(target)
      connection = { serverId: target.scopeId, channelId: target.conversationId }
    },
    leave: async () => { leaves++; connection = null },
    repair: async () => {},
    onError: (reason) => { throw reason },
    setTimer: clock.setTimer, clearTimer: clock.clearTimer,
  })
  runtime.configure({ type: 'voice_configuration', followUserId: 'target-id',
    targets: [
      { scopeId: 'server-a', conversationId: 'voice-a' },
      { scopeId: 'server-b', conversationId: 'voice-b' },
    ] })
  runtime.initialReady()
  try {
    await runtime.settled()
    await runtime.pollNow()
    assert.equal(connection?.channelId, 'voice-a')
    const playback = queue.run(() => playbackGate)
    rosters.set('voice-a', [])
    const poll = runtime.pollNow()
    await new Promise((resolve) => setImmediate(resolve))
    rosters.set('voice-b', [{ userId: 'target-id' }])
    assert.equal(runtime.voiceJoin({ userId: 'target-id', channelId: 'voice-b' }), true)
    releasePlayback()
    await playback
    await poll
    assert.equal(leaves, 1)
    assert.deepEqual(joins, [
      { scopeId: 'server-a', conversationId: 'voice-a' },
      { scopeId: 'server-b', conversationId: 'voice-b' },
    ])
    assert.equal(connection?.channelId, 'voice-b')
  } finally {
    releasePlayback()
    runtime.stop()
    await runtime.settled()
    await queue.settled()
  }
})

test('configuration replacement discards an in-flight roster result before membership changes', async () => {
  const clock = fakeTimers()
  const queue = createBoundedSerialQueue(16)
  let connection = null
  let releaseRefresh
  const refreshGate = new Promise((resolve) => { releaseRefresh = resolve })
  const refreshes = []
  const joins = []
  const runtime = createVoiceRuntime({
    voiceConnection: () => connection,
    voiceRoster: () => [{ userId: 'target-id' }],
    refreshVoiceRoster: async (scopeId) => {
      refreshes.push(scopeId)
      if (scopeId === 'old-server') await refreshGate
    },
  }, {
    enqueue: (operation) => queue.run(operation),
    join: async (target) => {
      joins.push(target)
      connection = { serverId: target.scopeId, channelId: target.conversationId }
    },
    onError: (reason) => { throw reason },
    setTimer: clock.setTimer, clearTimer: clock.clearTimer,
  })
  runtime.configure({ type: 'voice_configuration', followUserId: 'target-id',
    targets: [{ scopeId: 'old-server', conversationId: 'old-voice' }] })
  runtime.initialReady()
  try {
    await new Promise((resolve) => setImmediate(resolve))
    runtime.configure({ type: 'voice_configuration', followUserId: 'target-id',
      targets: [{ scopeId: 'new-server', conversationId: 'new-voice' }] })
    releaseRefresh()
    await runtime.settled()
    assert.deepEqual(joins, [])
    clock.fire()
    await runtime.settled()
    assert.deepEqual(refreshes, ['old-server', 'new-server'])
    assert.deepEqual(joins, [{ scopeId: 'new-server', conversationId: 'new-voice' }])
  } finally {
    releaseRefresh()
    runtime.stop()
    await runtime.settled()
    await queue.settled()
  }
})

test('voice configuration replacement reconciles a join completed by stale work', async () => {
  const clock = fakeTimers()
  let connection = null
  let releaseJoin
  const joinGate = new Promise((resolve) => { releaseJoin = resolve })
  let leaves = 0
  const activeClient = {
    voiceConnection: () => connection,
    voiceRoster: (channelId) => channelId === 'old'
      ? [{ userId: 'target-id' }] : [],
    refreshVoiceRoster: async () => {},
  }
  const runtime = createVoiceRuntime(activeClient, {
    join: async (target) => {
      connection = { serverId: target.scopeId, channelId: target.conversationId }
      await joinGate
    },
    leave: async () => { leaves++; connection = null }, repair: async () => {},
    setTimer: clock.setTimer, clearTimer: clock.clearTimer,
    onError: (reason) => { throw reason },
  })
  runtime.configure({ type: 'voice_configuration', followUserId: 'target-id',
    targets: [{ scopeId: 'server', conversationId: 'old' }] })
  runtime.initialReady()
  await new Promise((resolve) => setImmediate(resolve))
  runtime.configure({ type: 'voice_configuration', followUserId: 'target-id',
    targets: [{ scopeId: 'server', conversationId: 'new' }] })
  releaseJoin()
  await runtime.settled()
  assert.equal(connection?.channelId, 'old')
  assert.deepEqual(clock.active().map((timer) => timer.delay), [0])
  clock.fire()
  await runtime.settled()
  assert.equal(connection, null)
  assert.equal(leaves, 1)
  runtime.stop()
})

test('disabling or emptying voice follow cleans up an in-flight automatic join once', async () => {
  const disabledConfigurations = [
    { type: 'voice_configuration', followUserId: null,
      targets: [{ scopeId: 'server', conversationId: 'old' }] },
    { type: 'voice_configuration', followUserId: null, targets: [] },
  ]
  for (const disabled of disabledConfigurations) {
    const clock = fakeTimers()
    let connection = null
    let releaseJoin
    const joinGate = new Promise((resolve) => { releaseJoin = resolve })
    let leaves = 0
    const activeClient = {
      voiceConnection: () => connection,
      voiceRoster: () => [{ userId: 'target-id' }],
      refreshVoiceRoster: async () => {},
    }
    const runtime = createVoiceRuntime(activeClient, {
      join: async (target) => {
        connection = { serverId: target.scopeId, channelId: target.conversationId }
        await joinGate
      },
      leave: async () => { leaves++; connection = null }, repair: async () => {},
      setTimer: clock.setTimer, clearTimer: clock.clearTimer,
      onError: (reason) => { throw reason },
    })
    runtime.configure({ type: 'voice_configuration', followUserId: 'target-id',
      targets: [{ scopeId: 'server', conversationId: 'old' }] })
    runtime.initialReady()
    await new Promise((resolve) => setImmediate(resolve))
    runtime.configure(disabled)
    releaseJoin()
    await runtime.settled()
    assert.equal(connection?.channelId, 'old')
    assert.deepEqual(clock.active().map((timer) => timer.delay), [0])
    clock.fire()
    await runtime.settled()
    assert.equal(connection, null)
    assert.equal(leaves, 1)
    assert.deepEqual(clock.active(), [])
    runtime.stop()
  }
})

test('voice follower joins and leaves only configured rooms occupied by its target', async () => {
  const rosters = new Map([['voice-a', []], ['voice-b', []]])
  let connection = null
  const refreshes = []
  const joins = []
  const repairs = []
  let leaves = 0
  let interrupts = 0
  const activeClient = {
    voiceConnection: () => connection,
    voiceRoster: (channelId) => rosters.get(channelId) ?? [],
    refreshVoiceRoster: async (scopeId) => { refreshes.push(scopeId) },
  }
  const runtime = createVoiceRuntime(activeClient, {
    join: async (target) => {
      joins.push(target)
      connection = { serverId: target.scopeId, channelId: target.conversationId }
    },
    leave: async () => { leaves++; connection = null },
    repair: async (target) => { repairs.push(target) },
    interrupt: (departing) => { assert.equal(departing, true); interrupts++ },
    onError: (reason) => { throw reason },
    setTimer: () => ({ unref() {} }),
    clearTimer: () => {},
  })
  runtime.configure({
    type: 'voice_configuration', followUserId: 'TARGET-ID',
    targets: [
      { scopeId: 'server-a', conversationId: 'voice-a' },
      { scopeId: 'server-b', conversationId: 'voice-b' },
    ],
  })
  runtime.initialReady()
  await runtime.pollNow()
  assert.deepEqual(refreshes, ['server-a'])
  assert.equal(connection, null)

  rosters.set('voice-b', [{ userId: 'targetid', reconnecting: false }])
  await runtime.pollNow()
  assert.deepEqual(refreshes, ['server-a', 'server-b'])
  assert.deepEqual(joins, [{ scopeId: 'server-b', conversationId: 'voice-b' }])

  runtime.configure({
    type: 'voice_configuration', followUserId: 'targetid',
    targets: [
      { scopeId: 'server-a', conversationId: 'voice-a' },
      { scopeId: 'server-b', conversationId: 'voice-b' },
      { scopeId: 'server-c', conversationId: 'voice-c' },
    ],
  })
  await runtime.pollNow()
  assert.equal(connection?.channelId, 'voice-b')
  assert.equal(leaves, 0)
  assert.equal(interrupts, 0)
  assert.deepEqual(repairs, [{ scopeId: 'server-b', conversationId: 'voice-b' }])

  rosters.set('voice-b', [])
  assert.equal(runtime.voiceLeave({ userId: 'target-id', channelId: 'voice-b' }), true)
  await runtime.pollNow()
  assert.equal(connection, null)
  assert.equal(leaves, 1)
  assert.equal(interrupts, 2)

  rosters.set('voice-a', [{ userId: 'target-id', reconnecting: true }])
  assert.equal(runtime.voiceJoin({ userId: 'target-id', channelId: 'voice-a' }), true)
  await runtime.pollNow()
  assert.equal(connection?.channelId, 'voice-a')
  assert.equal(runtime.speakerAllowed(connection, 'SPEAKER-A'), false)
  assert.equal(runtime.speakerAllowed(connection, 'speaker-b'), false)

  runtime.manualLeave()
  connection = null
  await runtime.pollNow()
  assert.equal(connection, null)
  rosters.set('voice-a', [])
  runtime.voiceLeave({ userId: 'target-id', channelId: 'voice-a' })
  await runtime.pollNow()
  rosters.set('voice-a', [{ userId: 'target-id', reconnecting: false }])
  runtime.voiceJoin({ userId: 'target-id', channelId: 'voice-a' })
  await runtime.pollNow()
  assert.equal(connection?.channelId, 'voice-a')
  runtime.stop()
})

test('voice capture remains closed when room context collection is disabled', async () => {
  const activeClient = {
    voiceConnection: () => null,
    voiceRoster: () => [],
    refreshVoiceRoster: async () => {},
  }
  const runtime = createVoiceRuntime(activeClient, {
    onError: (reason) => { throw reason },
    setTimer: () => ({ unref() {} }),
    clearTimer: () => {},
  })
  const target = { serverId: 'server', channelId: 'voice' }
  runtime.configure({
    type: 'voice_configuration', followUserId: null,
    targets: [{
      scopeId: 'server', conversationId: 'voice',
    }],
  })
  assert.equal(runtime.speakerAllowed(target, 'abcdef'), false)
  assert.equal(runtime.speakerAllowed(target, 'other'), false)
  runtime.configure({
    type: 'voice_configuration', followUserId: null,
    targets: [{
      scopeId: 'server', conversationId: 'voice',
    }],
  })
  assert.equal(runtime.speakerAllowed(target, 'abcdef'), false)
  runtime.stop()
})

test('disabling voice follow leaves an automatically owned room with capture closed', async () => {
  const rosters = new Map([['voice', [{ userId: 'target-id' }]]])
  let connection = null
  let leaves = 0
  const activeClient = {
    voiceConnection: () => connection,
    voiceRoster: (channelId) => rosters.get(channelId) ?? [],
    refreshVoiceRoster: async () => {},
  }
  const runtime = createVoiceRuntime(activeClient, {
    join: async (target) => {
      connection = { serverId: target.scopeId, channelId: target.conversationId }
    },
    leave: async () => { leaves++; connection = null },
    repair: async () => {},
    onError: (reason) => { throw reason },
    setTimer: () => ({ unref() {} }),
    clearTimer: () => {},
  })
  const target = {
    scopeId: 'server', conversationId: 'voice',
  }
  runtime.configure({
    type: 'voice_configuration', followUserId: 'target-id', targets: [target],
  })
  runtime.initialReady()
  await runtime.pollNow()
  assert.equal(connection?.channelId, 'voice')

  runtime.configure({
    type: 'voice_configuration', followUserId: null, targets: [target],
  })
  await runtime.pollNow()
  assert.equal(connection, null)
  assert.equal(leaves, 1)
  assert.equal(runtime.speakerAllowed({ serverId: 'server', channelId: 'voice' },
    'speaker-id'), false)
  runtime.stop()
})

test('voice follower unwinds a join when the target leaves while it is in flight', async () => {
  const rosters = new Map([['voice-a', [{ userId: 'target-id' }]]])
  let connection = null
  let leaves = 0
  let interrupts = 0
  const activeClient = {
    voiceConnection: () => connection,
    voiceRoster: (channelId) => rosters.get(channelId) ?? [],
    refreshVoiceRoster: async () => {},
  }
  let runtime
  runtime = createVoiceRuntime(activeClient, {
    join: async (target) => {
      connection = { serverId: target.scopeId, channelId: target.conversationId }
      rosters.set(target.conversationId, [])
      runtime.voiceLeave({ userId: 'target-id', channelId: target.conversationId })
    },
    leave: async () => { leaves++; connection = null },
    repair: async () => {},
    interrupt: () => { interrupts++ },
    onError: (reason) => { throw reason },
    setTimer: () => ({ unref() {} }),
    clearTimer: () => {},
  })
  runtime.configure({
    type: 'voice_configuration', followUserId: 'target-id',
    targets: [{ scopeId: 'server-a', conversationId: 'voice-a' }],
  })
  runtime.initialReady()
  await runtime.pollNow()
  assert.equal(connection, null)
  assert.equal(leaves, 1)
  assert.equal(interrupts, 1)
  runtime.stop()
})

test('a presence change during an in-flight repair reconciles right after it, not a poll later', async () => {
  const tick = () => new Promise((resolve) => setImmediate(resolve))
  let connection = null
  let present = true
  let releaseRepair = null
  const calls = []
  const timers = []
  const runtime = createVoiceRuntime({
    user: { id: 'bot' }, voiceConnection: () => connection,
    voiceRoster: () => present ? [{ userId: 'u1' }] : [], refreshVoiceRoster: async () => {}, can: () => true,
  }, {
    join: async (target) => { calls.push('join'); connection = { serverId: target.scopeId, channelId: target.conversationId } },
    leave: async () => { calls.push('leave'); connection = null },
    repair: async () => { calls.push('repair'); await new Promise((resolve) => { releaseRepair = resolve }) },
    interrupt: () => calls.push('interrupt'),
    onError: (reason) => calls.push(`error:${reason.message}`),
    setTimer: (operation, delay) => { const timer = { operation, delay }; timers.push(timer); return timer },
    clearTimer: () => {},
  })
  runtime.configure({ type: 'voice_configuration', followUserId: 'u1',
    targets: [{ scopeId: 's', conversationId: 'a' }] })
  runtime.initialReady()
  for (let index = 0; index < 5; index++) await tick()
  assert.deepEqual(calls, ['join'])
  timers.pop().operation()
  for (let index = 0; index < 5; index++) await tick()
  assert.deepEqual(calls, ['join', 'repair'])
  // The followed user leaves while that pass is inside repair, past its presence read.
  present = false
  runtime.voiceLeave({ userId: 'u1', channelId: 'a' })
  releaseRepair()
  for (let index = 0; index < 10; index++) await tick()
  assert.equal(timers.at(-1).delay, 0)
  timers.pop().operation()
  for (let index = 0; index < 10; index++) await tick()
  assert.equal(connection, null)
  assert.equal(calls.filter((call) => call === 'leave').length, 1)
  runtime.stop()
})

test('a binding\'s leave acts only while the bot is in exactly its room', async () => {
  const target = { scopeId: 'server', conversationId: 'mine' }
  for (const [connection, outcome] of [
    [{ serverId: 'server', channelId: 'mine' }, 'left'],
    // Another Administrator's room in the same server, the same channel id in another server, and no room.
    [{ serverId: 'server', channelId: 'theirs' }, 'not_in_room'],
    [{ serverId: 'other-server', channelId: 'mine' }, 'not_in_room'],
    [null, 'not_in_room'],
  ]) {
    const calls = []
    const client = { voiceConnection: () => connection }
    assert.equal(await leaveExpectedVoiceRoom(client, target, {
      beforeLeave: () => calls.push('manualLeave'), leave: async () => { calls.push('leave') } }), outcome)
    // Elsewhere nothing happens: no leave, and voice-follow is not suppressed.
    assert.deepEqual(calls, outcome === 'left' ? ['manualLeave', 'leave'] : [])
  }
})

test('only a leave for the current room or a join elsewhere interrupts the room\'s capture and playback', () => {
  const connection = { serverId: 'server', channelId: 'theirs' }
  const command = (type, conversationId) => ({ type, operationId: 'o', scopeId: 'server', conversationId })
  assert.equal(voiceCommandChangesRoom(connection, command('voice_leave', 'theirs')), true)
  assert.equal(voiceCommandChangesRoom(connection, command('voice_leave', 'mine')), false)
  assert.equal(voiceCommandChangesRoom(null, command('voice_leave', 'mine')), false)
  assert.equal(voiceCommandChangesRoom(connection, command('voice_join', 'mine')), true)
  assert.equal(voiceCommandChangesRoom(connection, command('voice_join', 'theirs')), false)
  assert.equal(voiceCommandChangesRoom(null, command('voice_join', 'mine')), false)
  assert.equal(voiceCommandChangesRoom(connection, command('voice_play', 'theirs')), false)
})

test('a failed media detach still leaves the voice room and keeps the detach failure', async () => {
  const detachFailure = new Error('detach failed')
  let connection = { serverId: 's', channelId: 'a' }
  let leaves = 0
  const client = { voiceConnection: () => connection,
    async leaveVoice() { leaves++; connection = null } }
  await assert.rejects(leaveVoiceSession(client, async () => { throw detachFailure }),
    (error) => error === detachFailure)
  assert.equal(leaves, 1)
  assert.equal(connection, null)
  await leaveVoiceSession(client, async () => {})
  assert.equal(leaves, 1, 'no leave without a room')
  connection = { serverId: 's', channelId: 'a' }
  const leaveFailure = new Error('leave failed')
  await assert.rejects(leaveVoiceSession({ voiceConnection: () => connection,
    async leaveVoice() { throw leaveFailure } }, async () => { throw detachFailure }),
  (error) => error instanceof AggregateError && error.errors[0] === detachFailure
    && error.errors[1] === leaveFailure)
})

test('voice follower bounds cross-server roster refreshes to one per second', async () => {
  const refreshes = []
  const delays = []
  const activeClient = {
    voiceConnection: () => null,
    voiceRoster: () => [],
    refreshVoiceRoster: async (scopeId) => { refreshes.push(scopeId) },
  }
  const runtime = createVoiceRuntime(activeClient, {
    onError: (reason) => { throw reason },
    setTimer: (_operation, delay) => {
      delays.push(delay)
      return { unref() {} }
    },
    clearTimer: () => {},
  })
  runtime.configure({
    type: 'voice_configuration', followUserId: 'target-id',
    targets: Array.from({ length: 20 }, (_, index) => ({
      scopeId: `server-${index}`, conversationId: `voice-${index}`,
    })),
  })
  runtime.initialReady()
  await runtime.settled()
  assert.deepEqual(refreshes, ['server-0'])
  assert.deepEqual(delays, [1_000])
  runtime.stop()
})

test('voice follower validates its current server first after reconnect', async () => {
  const rosters = new Map([['voice-a', []], ['voice-b', [{ userId: 'target-id' }]]])
  const refreshes = []
  let connection = null
  let leaves = 0
  const activeClient = {
    voiceConnection: () => connection,
    voiceRoster: (channelId) => rosters.get(channelId) ?? [],
    refreshVoiceRoster: async (scopeId) => { refreshes.push(scopeId) },
  }
  const runtime = createVoiceRuntime(activeClient, {
    join: async (target) => {
      connection = { serverId: target.scopeId, channelId: target.conversationId }
    },
    leave: async () => { leaves++; connection = null },
    repair: async () => {},
    onError: (reason) => { throw reason },
    setTimer: () => ({ unref() {} }),
    clearTimer: () => {},
  })
  runtime.configure({
    type: 'voice_configuration', followUserId: 'target-id',
    targets: [
      { scopeId: 'server-a', conversationId: 'voice-a' },
      { scopeId: 'server-b', conversationId: 'voice-b' },
    ],
  })
  runtime.initialReady()
  await runtime.pollNow()
  await runtime.pollNow()
  assert.equal(connection?.channelId, 'voice-b')
  refreshes.length = 0

  runtime.reconnected()
  await runtime.pollNow()
  assert.deepEqual(refreshes, ['server-b'])
  assert.equal(connection?.channelId, 'voice-b')
  assert.equal(leaves, 0)
  runtime.stop()
})

test('ambiguous cross-server voice events defer to scoped roster snapshots', async () => {
  const rosters = new Map([['server-a', [{ userId: 'target-id' }]], ['server-b', []]])
  let selectedScope = null
  let connection = null
  let leaves = 0
  const activeClient = {
    voiceConnection: () => connection,
    voiceRoster: () => rosters.get(selectedScope) ?? [],
    refreshVoiceRoster: async (scopeId) => { selectedScope = scopeId },
  }
  // The SDK refresh is server-scoped even though its cached roster read is
  // channel-scoped. These synthetic targets intentionally share a channel ID.
  const runtime = createVoiceRuntime(activeClient, {
    join: async (target) => {
      connection = { serverId: target.scopeId, channelId: target.conversationId }
    },
    leave: async () => { leaves++; connection = null },
    repair: async () => {},
    onError: (reason) => { throw reason },
    setTimer: () => ({ unref() {} }),
    clearTimer: () => {},
  })
  runtime.configure({
    type: 'voice_configuration', followUserId: 'target-id',
    targets: [
      { scopeId: 'server-a', conversationId: 'shared-channel' },
      { scopeId: 'server-b', conversationId: 'shared-channel' },
    ],
  })
  runtime.initialReady()
  await runtime.pollNow()
  assert.equal(connection?.serverId, 'server-a')
  assert.equal(runtime.voiceLeave({
    userId: 'target-id', channelId: 'shared-channel',
  }), true)
  await runtime.pollNow()
  assert.equal(connection?.serverId, 'server-a')
  assert.equal(leaves, 0)
  runtime.stop()
})

test('voice receive has one bounded provider-neutral handoff', () => {
  const utterance = voiceUtteranceEnvelope({
    eventKey: 'voice:one', messageId: 'one', scopeId: 'server',
    conversationId: 'voice', userId: 'speaker', userDisplayName: 'Speaker',
    audioPath: '/tmp/media/one.wav', mediaType: 'audio/wav',
    occurredAt: '2026-09-01T00:00:00Z',
  })
  assert.equal(utterance.type, 'voice_utterance')
  assert.throws(() => voiceUtteranceEnvelope({
    ...utterance, mediaType: 'text/plain',
  }), /Invalid Cloak voice utterance/)
})

test('voice receive segments PCM speech and writes a valid bounded WAV payload', () => {
  const segmenter = new PcmUtteranceSegmenter({
    sampleRate: 8_000, channels: 1, threshold: 100,
    preRollMs: 10, minimumSpeechMs: 20, trailingSilenceMs: 20,
    maximumUtteranceMs: 1_000,
  })
  const frame = (sample) => ({
    data: new Int16Array(80).fill(sample), sampleRate: 8_000,
    channels: 1, samplesPerChannel: 80,
  })
  assert.deepEqual([...segmenter.push(frame(0))], [])
  assert.deepEqual([...segmenter.push(frame(1_000))], [])
  assert.deepEqual([...segmenter.push(frame(1_000))], [])
  assert.deepEqual([...segmenter.push(frame(0))], [])
  const [pcm] = segmenter.push(frame(0))
  assert.ok(Buffer.isBuffer(pcm))
  assert.equal(pcm.length, 800)
  const wave = pcm16Wave(pcm, 8_000, 1)
  assert.equal(wave.toString('ascii', 0, 4), 'RIFF')
  assert.equal(wave.toString('ascii', 8, 12), 'WAVE')
  assert.equal(wave.readUInt32LE(24), 8_000)
  assert.equal(wave.readUInt16LE(34), 16)
  assert.equal(wave.readUInt32LE(40), pcm.length)
  assert.deepEqual(wave.subarray(44), pcm)
  assert.throws(() => pcm16Wave(Buffer.alloc(3), 8_000, 1), /Invalid Cloak PCM/)

  const abandoned = new PcmUtteranceSegmenter({
    sampleRate: 8_000, channels: 1, threshold: 100,
    minimumSpeechMs: 10, maximumUtteranceMs: 1_000,
  })
  assert.deepEqual([...abandoned.push(frame(1_000))], [])
  abandoned.discard()
  assert.equal(abandoned.finish(), null)

  assert.throws(() => new PcmUtteranceSegmenter({
    sampleRate: 8_000, channels: 1, preRollMs: 1_001,
    maximumUtteranceMs: 1_000,
  }), /exceed the media limit/)
  assert.throws(() => new PcmUtteranceSegmenter({
    sampleRate: 192_000, channels: 8, maximumUtteranceMs: 60_000,
  }), /exceed the media limit/)
  const oversizedFrame = new Int16Array(Math.floor((25 * 1024 * 1024 - 44) / 2) + 1)
  assert.throws(() => [...segmenter.push({
    data: oversizedFrame, sampleRate: 8_000, channels: 1,
    samplesPerChannel: oversizedFrame.length,
  })], /invalid PCM frame/)

  const tinyFrames = new PcmUtteranceSegmenter({
    sampleRate: 8_000, channels: 1, threshold: 100,
    preRollMs: 0, minimumSpeechMs: 1, trailingSilenceMs: 1_000,
    maximumUtteranceMs: 1_000,
  })
  const tinyFrame = {
    data: new Int16Array([1_234]), sampleRate: 8_000,
    channels: 1, samplesPerChannel: 1,
  }
  let tinyPcm = null
  for (let index = 0; index < 7_999; index++)
    assert.deepEqual([...tinyFrames.push(tinyFrame)], [])
  assert.ok(tinyFrames.retainedChunkCount <= 16)
  const tinyOutputs = [...tinyFrames.push(tinyFrame)]
  tinyPcm = tinyOutputs[0]
  assert.equal(tinyFrames.retainedChunkCount, 0)
  const expectedTinyPcm = Buffer.alloc(16_000)
  for (let offset = 0; offset < expectedTinyPcm.length; offset += 2)
    expectedTinyPcm.writeInt16LE(1_234, offset)
  assert.deepEqual(tinyPcm, expectedTinyPcm)

  const crossing = new PcmUtteranceSegmenter({
    sampleRate: 8_000, channels: 1, threshold: 100,
    preRollMs: 0, minimumSpeechMs: 1, trailingSilenceMs: 100,
    maximumUtteranceMs: 100,
  })
  const crossingData = new Int16Array(1_000)
  crossingData.fill(1_000, 0, 800)
  crossingData.fill(2_000, 800)
  const crossed = [...crossing.push({
    data: crossingData, sampleRate: 8_000, channels: 1,
    samplesPerChannel: crossingData.length,
  })]
  assert.equal(crossed.length, 1)
  assert.equal(crossed[0].length, 1_600)
  assert.equal(crossed[0].readInt16LE(0), 1_000)
  assert.equal(crossed[0].readInt16LE(crossed[0].length - 2), 1_000)
  const crossingSuffix = crossing.finish()
  assert.equal(crossingSuffix.length, 400)
  assert.equal(crossingSuffix.readInt16LE(0), 2_000)
  assert.equal(crossingSuffix.readInt16LE(crossingSuffix.length - 2), 2_000)

  const preRolledSplit = new PcmUtteranceSegmenter({
    sampleRate: 8_000, channels: 1, threshold: 100,
    preRollMs: 5, minimumSpeechMs: 1, trailingSilenceMs: 10,
    maximumUtteranceMs: 10,
  })
  const retainedSilence = new Int16Array(40)
  assert.deepEqual([...preRolledSplit.push({
    data: retainedSilence, sampleRate: 8_000, channels: 1,
    samplesPerChannel: retainedSilence.length,
  })], [])
  const longSpeech = new Int16Array(200)
  for (let index = 0; index < longSpeech.length; index++)
    longSpeech[index] = 1_000 + index
  const preRolledOutputs = [...preRolledSplit.push({
    data: longSpeech, sampleRate: 8_000, channels: 1,
    samplesPerChannel: longSpeech.length,
  })]
  assert.deepEqual(preRolledOutputs.map((output) => output.length), [160, 160, 160])
  const preRolledPcm = Buffer.concat(preRolledOutputs)
  const preRolledSamples = new Int16Array(
    preRolledPcm.buffer, preRolledPcm.byteOffset, 240)
  assert.deepEqual([...preRolledSamples], [
    ...retainedSilence, ...longSpeech,
  ])
  assert.equal(preRolledSplit.finish(), null)

  const shortContinuation = new PcmUtteranceSegmenter({
    sampleRate: 8_000, channels: 1, threshold: 100,
    preRollMs: 0, minimumSpeechMs: 5, trailingSilenceMs: 10,
    maximumUtteranceMs: 10,
  })
  const continuedSpeech = new Int16Array(100)
  for (let index = 0; index < continuedSpeech.length; index++)
    continuedSpeech[index] = 2_000 + index
  const continuedOutputs = [...shortContinuation.push({
    data: continuedSpeech, sampleRate: 8_000, channels: 1,
    samplesPerChannel: continuedSpeech.length,
  })]
  continuedOutputs.push(shortContinuation.finish())
  assert.deepEqual(continuedOutputs.map((output) => output.length), [160, 40])
  const continuedPcm = Buffer.concat(continuedOutputs)
  assert.deepEqual([...new Int16Array(
    continuedPcm.buffer, continuedPcm.byteOffset, continuedSpeech.length)],
  [...continuedSpeech])

  assert.throws(() => new PcmUtteranceSegmenter({
    sampleRate: 8_000, channels: 1, preRollMs: 6,
    minimumSpeechMs: 5, maximumUtteranceMs: 10,
  }), /settings exceed the media limit/)

  const silentSegmenters = Array.from({ length: 1_000 }, () =>
    new PcmUtteranceSegmenter())
  const silentFrame = {
    data: new Int16Array(160), sampleRate: 16_000,
    channels: 1, samplesPerChannel: 160,
  }
  for (const silent of silentSegmenters) {
    for (let index = 0; index < 100; index++)
      assert.deepEqual([...silent.push(silentFrame)], [])
    assert.equal(silent.retainedCapacityBytes, 8_000)
    assert.equal(silent.retainedChunkCount, 1)
  }
  assert.equal(silentSegmenters.reduce(
    (total, silent) => total + silent.retainedCapacityBytes, 0), 8_000_000)
})

test('voice receive consumes already-live merged tracks and filters before PCM work', async () => {
  const frame = (sample) => ({
    data: new Int16Array(160).fill(sample), sampleRate: 16_000,
    channels: 1, samplesPerChannel: 160,
  })
  const utterances = []
  const frames = {
    async *[Symbol.asyncIterator]() {
      // A denied stream never enters the segmenter, even if its frame is bad.
      yield { identity: 'denied', frame: null }
      // These frames model a track that was already live when the consumer was
      // opened. The merged SDK iterator replays that tap without a new event.
      for (let index = 0; index < 20; index++)
        yield { identity: 'speaker', frame: frame(1_000) }
    },
  }
  await consumeVoiceFrames(frames, (identity) => identity === 'speaker',
    async (identity, pcm) => utterances.push({ identity, pcm }))
  assert.equal(utterances.length, 1)
  assert.equal(utterances[0].identity, 'speaker')
  assert.ok(Buffer.isBuffer(utterances[0].pcm))
  assert.equal(utterances[0].pcm.length, 6_400)
  await assert.rejects(() => consumeVoiceFrames({}, () => true, async () => {}),
    /Invalid Cloak voice frame consumer/)
})

test('voice source completion counts only current speaking peers', { timeout: 5_000 }, async t => {
  for (const [peerState, expectedOverlap] of [
    ['stays', true], ['leaves', false], ['rejoins', false],
    ['mutes before target end', false], ['unmutes before target end without new PCM', false],
    ['mutes after target end', true],
    ['buffered speaking frame arrives after mute', true],
    ['buffered speaking frame arrives at mute time', true],
    ['mute time coincides with target end', true], ['mute time is unknown', true],
  ]) {
    await t.test(peerState, async () => {
      const sampleRate = 16_000
      const speechMs = 10_000
      const frameMs = 10
      const samplesPerChannel = sampleRate * frameMs / 1_000
      const frameCount = speechMs / frameMs
      const frame = () => ({
        data: new Int16Array(samplesPerChannel).fill(1_000), sampleRate, channels: 1, samplesPerChannel,
      })
      const session = new EventEmitter()
      const progress = new EventEmitter()
      const peerStarted = once(progress, 'peer-started')
      const peerRelease = once(progress, 'peer-release')
      const targetFinished = once(progress, 'target-finished')
      const deliverBufferedFrame = once(progress, 'deliver-buffered-frame')
      const processedBufferedFrame = once(progress, 'processed-buffered-frame')
      const hasBufferedFrame = peerState.startsWith('buffered')
      const speakers = new Set(['target', 'peer'])
      let clock = 0
      let muted = false
      let version = 0
      let invalidate
      let observed
      let targetFrames = 0
      const receiver = createVoiceFrameReceiver(session, {
        releaseFrame() {},
        now: () => clock,
        async retireSourceHandoffs(source) {
          if (source.identity !== 'target') return
          await targetFinished
          // The roster changes after the last target PCM frame and before source_end.
          if (peerState === 'leaves' || peerState === 'rejoins') {
            speakers.delete('peer')
            version++
            invalidate()
            if (peerState === 'rejoins') {
              speakers.add('peer')
              version++
            }
          }
          if (peerState === 'mutes before target end' || peerState === 'unmutes before target end without new PCM' || hasBufferedFrame) {
            clock++
            mutePeer()
            if (peerState === 'unmutes before target end without new PCM') {
              clock++
              muted = false
              receiver.refreshMuteState(isSpeakerMuted)
            }
            if (hasBufferedFrame) {
              if (peerState === 'buffered speaking frame arrives after mute') clock++
              progress.emit('deliver-buffered-frame')
              await processedBufferedFrame
            }
            clock++
          }
        },
      })
      const isSpeakerMuted = identity => muted && identity === 'peer'
      const mutePeer = () => {
        muted = true
        receiver.refreshMuteState(isSpeakerMuted)
      }
      async function* frames() {
        for await (const item of receiver) {
          if (item.kind === 'source_end' && item.identity === 'target') {
            // Deliver the buffered completion after the roster has already observed the mute.
            if (peerState === 'mutes after target end') { clock++; mutePeer() }
            if (peerState === 'mute time coincides with target end') mutePeer()
            if (peerState === 'mute time is unknown') muted = true
          }
          yield item
        }
      }
      const work = consumeVoiceFrames(frames(), identity => speakers.has(identity), async (identity, _, { turn }) => {
        if (identity !== 'target') return
        observed = turn
        progress.emit('peer-release')
        await receiver.close()
      }, {
        now: () => clock,
        isSpeakerMuted,
        muteObservedAt: sourceId => receiver.muteObservedAt(sourceId),
        speakerVersion: () => version,
        registerInvalidation: callback => { invalidate = callback },
        turnModels: {
          speaker(identity) {
            return {
              decides: true,
              speaking: false,
              observe(_, loud) {
                this.speaking = loud
                if (identity === 'peer' && loud) {
                  progress.emit(muted ? 'processed-buffered-frame' : 'peer-started')
                }
                if (identity === 'target' && ++targetFrames === frameCount) progress.emit('target-finished')
              },
              maybeScore() {},
              noteDropped() {},
              reset() { this.speaking = false },
              forget() {},
              summarize({ speechSamples }) { return { speechMs: speechSamples * 1_000 / sampleRate } },
            }
          },
        },
      })
      session.emit('audio', { identity: 'peer', frames: (async function *() {
        yield frame()
        if (hasBufferedFrame) {
          await deliverBufferedFrame
          yield frame()
        }
        await peerRelease
      })() })
      session.emit('audio', { identity: 'target', frames: (async function *() {
        await peerStarted
        for (let i = 0; i < frameCount; i++) yield frame()
      })() })
      await work
      assert.deepEqual(observed, { speechMs, othersSpeaking: expectedOverlap })
    })
  }
})

test('voice receive refreshes only already-present allowed speaker tracks', async () => {
  const subscriptions = []
  await refreshAllowedVoiceSubscriptions({
    identity: 'bot',
    installedIdentities: ['bot', 'allowed', 'denied'],
    setSubscribed: async (identity, subscribed) =>
      subscriptions.push([identity, subscribed]),
  }, (identity) => identity === 'allowed')
  assert.deepEqual(subscriptions, [['allowed', false], ['allowed', true]])

  await assert.rejects(() => refreshAllowedVoiceSubscriptions({
    identity: 'bot', installedIdentities: ['allowed'],
    setSubscribed: async () => { throw new Error('gone') },
  }, () => true), /could not refresh an allowed voice track/)
})

test('voice media follows an SDK rejoin only onto the still-current membership', async () => {
  const previous = { token: 'old-credential', channelId: 'voice' }
  const replacement = { token: 'fresh-credential', channelId: 'voice' }
  let current = replacement, attached = previous
  const calls = []
  const client = { voiceConnection: () => current }
  const restore = () => restoreVoiceMediaAfterRejoin(client, replacement, () => attached,
    async () => { calls.push('detach'); attached = null },
    async (connection) => { calls.push(['attach', connection]); attached = connection })
  assert.equal(await restore(), true)
  assert.deepEqual(calls, ['detach', ['attach', replacement]])

  // The reconnect path and a queued duplicate cannot attach the same seat twice.
  calls.length = 0
  assert.equal(await restore(), false)
  assert.deepEqual(calls, [])

  // A later leave or rejoin owns any newer membership; never attach a stale one.
  for (const later of [null, { token: 'newer-credential', channelId: 'voice' }]) {
    current = later
    attached = previous
    assert.equal(await restore(), false)
    assert.deepEqual(calls, [])
  }
  await assert.rejects(() => restoreVoiceMediaAfterRejoin({}, replacement, () => null,
    async () => {}, async () => {}), /Invalid Cloak voice rejoin handoff/)
  await assert.rejects(() => restoreVoiceMediaAfterRejoin(client, null, () => null,
    async () => {}, async () => {}), /Invalid Cloak voice rejoin handoff/)
})

test('only an engine room drop releases an SDK voice session, not an owner detach', async () => {
  const lost = []
  let close
  const dropped = { closed: new Promise(resolve => { close = resolve }) }
  observeVoiceRoomLoss(dropped, info => lost.push(info))
  close({ reason: 'disconnected', disconnectReason: 4 })
  const detached = { closed: Promise.resolve({ reason: 'detached', disconnectReason: null }) }
  observeVoiceRoomLoss(detached, info => lost.push(info))
  await new Promise(resolve => setImmediate(resolve))
  assert.deepEqual(lost, [{ reason: 'disconnected', disconnectReason: 4 }])
  assert.throws(() => observeVoiceRoomLoss({}, () => {}), /Invalid Cloak voice session lifecycle/)
})

test('queued moderator-disconnect cleanup preserves a replacement voice session', async () => {
  const calls = []
  const activeClient = { voiceConnection: () => null }
  assert.equal(await releaseVoiceMediaAfterDisconnect(
    activeClient, async () => calls.push('detach')), true)
  assert.deepEqual(calls, ['detach'])

  activeClient.voiceConnection = () => ({ channelId: 'rejoined' })
  assert.equal(await releaseVoiceMediaAfterDisconnect(
    activeClient, async () => calls.push('stale-detach')), false)
  assert.deepEqual(calls, ['detach'])
  await assert.rejects(() => releaseVoiceMediaAfterDisconnect({}, async () => {}),
    /Invalid Cloak voice disconnect handoff/)
})

test('voice playback rejects a room change before playback begins', () => {
  const command = { scopeId: 'server', conversationId: 'source-room' }
  assert.doesNotThrow(() => validateVoicePlaybackTarget(command,
    { serverId: 'server', channelId: 'source-room' }))
  for (const connection of [null,
    { serverId: 'server', channelId: 'new-room' },
    { serverId: 'other-server', channelId: 'source-room' }]) {
    assert.throws(() => validateVoicePlaybackTarget(command, connection), /no longer connected/)
  }
})

test('voice session changes stop and invalidate an active playback', () => {
  const interlock = new VoicePlaybackInterlock()
  const generation = interlock.begin()
  let stops = 0
  interlock.interrupt({ player: { stop: () => stops++ } })
  assert.equal(stops, 1)
  assert.equal(interlock.interrupted(generation), true)
  assert.equal(interlock.interrupted(interlock.begin()), false)
  assert.doesNotThrow(() => interlock.interrupt(null))
})

test('activity commands map phases, delay, digits, and overflow exactly', () => {
  const command = { activityId: 'activity', conversationKind: 'group',
    scopeId: 'server', conversationId: 'channel',
    groupId: 'group', messageId: 'message', userId: 'user',
    occurredAt: '2026-01-02T03:04:05Z', phase: 'thinking',
    isProviderDelayed: false, activeSubagentCount: 0 }
  assert.equal(validateActivityCommand(command), command)
  const ids = resolveActivityReactionIds(activityEmojiCatalog())
  assert.deepEqual(activityReactions(command, ids), [ids['🧠']])
  assert.deepEqual(activityReactions({ ...command, phase: 'using_tools',
    isProviderDelayed: true, activeSubagentCount: 3 }, ids), [ids['🛠️'], ids['⏳'], ids['3️⃣']])
  assert.deepEqual(activityReactions({ ...command, phase: null,
    activeSubagentCount: 10 }, ids), [ids['9️⃣'], ids['➕']])
  assert.deepEqual(activityReactions({ ...command, phase: null,
    activeSubagentCount: 0 }, ids), [])
  assert.throws(() => validateActivityCommand({ ...command, phase: 'cloak-specific' }),
    /Invalid Cloak activity/)
  assert.throws(() => validateActivityCommand({ ...command, activeSubagentCount: -1 }),
    /Invalid Cloak activity/)
  const message = { isDM: false, messageId: 'message', serverId: 'server',
    channelId: 'channel', authorId: 'user' }
  assert.equal(matchesActivityMessage(command, message), true)
  assert.equal(matchesActivityMessage(command, { ...message, authorId: 'other' }), false)
  assert.equal(matchesActivityMessage(command, { ...message, channelId: 'other' }), false)
  const threadCommand = { ...command, conversationId: 'parent', threadId: 'thread' }
  const threadMessage = { ...message, channelId: 'thread', threadId: 'thread',
    threadParentId: 'parent' }
  assert.equal(matchesActivityMessage(threadCommand, threadMessage), true)
  assert.equal(matchesActivityMessage(threadCommand,
    { ...threadMessage, threadParentId: 'other' }), false)
  const directCommand = { ...command, conversationKind: 'direct', scopeId: null,
    conversationId: 'dm', groupId: null }
  const directMessage = { ...message, isDM: true, serverId: null, channelId: 'dm' }
  assert.equal(validateActivityCommand(directCommand), directCommand)
  assert.equal(matchesActivityMessage(directCommand, directMessage), true)
  assert.throws(() => validateActivityCommand({ ...directCommand, scopeId: 'server' }),
    /Invalid direct Cloak activity/)
})

test('activity reactions canonicalize numeric Cloak catalog IDs to wire strings', () => {
  const ids = resolveActivityReactionIds(activityEmojiCatalog())
  const command = { activityId: 'activity', scopeId: 'server', conversationId: 'channel',
    conversationKind: 'group',
    groupId: 'group', messageId: 'message', userId: 'user', phase: 'using_tools',
    isProviderDelayed: true, activeSubagentCount: 3 }
  assert.deepEqual(activityReactions(command, ids), ['102', '105', '108'])
  assert.equal(typeof ids['👀'], 'string')
  assert.equal(Object.isFrozen(ids), true)
})

test('activity catalog preserves valid string IDs and compares canonical forms', () => {
  const catalog = activityEmojiCatalog()
  catalog.emojis[0].id = 'eyes'
  catalog.emojis.push({ character: '🧠', id: '101' })
  const ids = resolveActivityReactionIds(catalog)
  assert.equal(ids['👀'], 'eyes')
  assert.equal(ids['🧠'], '101')
})

test('activity catalog matching normalizes Unicode variation selectors', () => {
  const ids = resolveActivityReactionIds(activityEmojiCatalog({
    stripVariationSelectors: true,
  }))
  assert.equal(ids['🛠️'], '102')
  assert.equal(ids['1️⃣'], '106')
  assert.equal(ids['✍️'], '104')
})

test('activity catalog resolution rejects malformed and incomplete payloads', () => {
  assert.throws(() => resolveActivityReactionIds(null), /malformed emoji catalog/)
  assert.throws(() => resolveActivityReactionIds({ emojis: {} }), /malformed emoji catalog/)
  assert.throws(() => resolveActivityReactionIds({ emojis: [null] }),
    /malformed emoji catalog entry/)
  const incomplete = activityEmojiCatalog()
  incomplete.emojis.pop()
  assert.throws(() => resolveActivityReactionIds(incomplete),
    /missing required activity reactions: ➕/)
  const duplicateId = activityEmojiCatalog()
  duplicateId.emojis[1].id = duplicateId.emojis[0].id
  assert.throws(() => resolveActivityReactionIds(duplicateId),
    /activity reactions 👀 and 🧠 with the same catalog ID/)
})

test('nonterminal activity updates accumulate phase and delay reactions', async () => {
  const ids = resolveActivityReactionIds(activityEmojiCatalog())
  const operations = []
  const state = createActivityReactionState()
  state.knownPresent.add(ids['👀'])
  const applied = await reconcileActivityReactions({
    unreact: async (reaction) => operations.push(['remove', reaction]),
    react: async (reaction) => {
      operations.push(['add', reaction])
      if (reaction === ids['⏳']) throw Object.assign(new Error('already present'), { code: -6 })
    },
  }, state, [ids['🧠'], ids['⏳']],
    activityReactionCleanupIds(ids), activityCounterReactionCleanupIds(ids))
  assert.deepEqual(operations, [
    ['add', '101'], ['add', '105'],
  ])
  assert.equal(operations.every(([, reaction]) => typeof reaction === 'string'), true)
  assert.equal(applied, state)
  assert.deepEqual([...state.knownPresent], ['100', '101', '105'])
})

test('subagent counters replace one another and zero removes the counter only', async () => {
  const ids = resolveActivityReactionIds(activityEmojiCatalog())
  const operations = []
  const message = {
    unreact: async (reaction) => operations.push(['remove', reaction]),
    react: async (reaction) => operations.push(['add', reaction]),
  }
  const cleanup = activityReactionCleanupIds(ids)
  const counters = activityCounterReactionCleanupIds(ids)
  const state = createActivityReactionState()
  for (const reaction of [ids['👀'], ids['9️⃣'], ids['➕']])
    state.knownPresent.add(reaction)
  await reconcileActivityReactions(message, state,
    [ids['🛠️'], ids['3️⃣']], cleanup, counters)
  assert.deepEqual(operations, [
    ['remove', '114'], ['remove', '115'], ['add', '102'], ['add', '108'],
  ])
  assert.deepEqual([...state.knownPresent], ['100', '102', '108'])

  operations.length = 0
  const zeroSubagents = activityReactions({
    activityId: 'activity', conversationKind: 'group',
    scopeId: 'server', conversationId: 'channel',
    messageId: 'message', userId: 'user', phase: 'responding',
    isProviderDelayed: false, activeSubagentCount: 0,
  }, ids)
  await reconcileActivityReactions(message, state, zeroSubagents, cleanup, counters)
  assert.deepEqual(operations, [
    ['remove', '108'], ['add', '104'],
  ])
  assert.deepEqual([...state.knownPresent], ['100', '102', '104'])
  assert.equal(operations.some(([, reaction]) => reaction === '0️⃣'), false)
})

test('normal terminal activity removes only reactions known to this bridge', async () => {
  const ids = resolveActivityReactionIds(activityEmojiCatalog())
  const removed = []
  const added = []
  const state = createActivityReactionState()
  for (const reaction of [ids['👀'], ids['🧠'], ids['3️⃣']])
    state.knownPresent.add(reaction)
  const applied = await reconcileActivityReactions({
    unreact: async (reaction) => removed.push(reaction),
    react: async (reaction) => added.push(reaction),
  }, state, [],
    activityReactionCleanupIds(ids), activityCounterReactionCleanupIds(ids))
  assert.deepEqual(removed, [ids['👀'], ids['🧠'], ids['3️⃣']])
  assert.equal([...removed, ...added].every((reaction) => typeof reaction === 'string'), true)
  assert.deepEqual(added, [])
  assert.equal(applied, state)
  assert.deepEqual([...state.knownPresent], [])
})

test('unknown recovered activity preserves catalog statuses and converges only catalog counter IDs', async () => {
  const ids = resolveActivityReactionIds(activityEmojiCatalog())
  const removed = []
  const added = []
  const state = createActivityReactionState(true)
  const applied = await reconcileActivityReactions({
    unreact: async (reaction) => {
      removed.push(reaction)
      if (reaction === ids['1️⃣']) throw Object.assign(new Error('already absent'), { code: -7 })
    },
    react: async (reaction) => added.push(reaction),
  }, state, [ids['🧠'], ids['2️⃣']], activityReactionCleanupIds(ids),
    activityCounterReactionCleanupIds(ids))
  assert.equal(removed.includes(ids['👀']), false)
  assert.equal(removed.includes(ids['✍️']), false)
  assert.equal(removed.includes(ids['1️⃣']), true)
  assert.equal(removed.includes(ids['2️⃣']), false)
  // Only catalog IDs: raw-character reactions from before catalog IDs are left in place.
  const counterIds = ['1️⃣', '3️⃣', '4️⃣', '5️⃣', '6️⃣', '7️⃣', '8️⃣', '9️⃣', '➕'].map((reaction) => ids[reaction])
  assert.deepEqual(removed, counterIds)
  assert.equal([...removed, ...added].every((reaction) => typeof reaction === 'string'), true)
  assert.deepEqual(added, ['101', '107'])
  assert.equal(applied, state)
  assert.deepEqual([...state.knownPresent], ['101', '107'])
  assert.equal(state.recovered, true)
})

test('terminal cleanup checkpoints a successful prefix across reaction throttling', async () => {
  const state = createActivityReactionState()
  for (const reaction of ['seen', 'thinking', 'counter']) state.knownPresent.add(reaction)
  const operations = []
  let throttled = false
  const message = {
    unreact: async (reaction) => {
      operations.push(reaction)
      if (reaction === 'thinking' && !throttled) {
        throttled = true
        throw new CloakActionError(
          Op.UPDATE_MESSAGE_REACTIONS, -9, 'rate limited (bot reaction throttle)')
      }
    },
    react: async () => assert.fail('terminal activity must not add reactions'),
  }

  await assert.rejects(
    reconcileActivityReactions(message, state, [], ['seen', 'thinking', 'counter'], ['counter']),
    (reason) => reason instanceof CloakActionError && reason.code === -9)
  assert.deepEqual(operations, ['seen', 'thinking'])
  assert.deepEqual([...state.knownPresent], ['counter'])
  assert.deepEqual([...state.knownAbsent], ['seen'])
  assert.deepEqual([...state.uncertainRemovals], ['thinking'])

  operations.length = 0
  await reconcileActivityReactions(
    message, state, [], ['seen', 'thinking', 'counter'], ['counter'])
  assert.deepEqual(operations, ['counter', 'thinking'])
  assert.deepEqual([...state.knownPresent], [])
  assert.deepEqual([...state.uncertainRemovals], [])
})

test('ambiguous counter add is removed when a newer count supersedes it', async () => {
  const state = createActivityReactionState()
  for (const reaction of ['seen', 'old-count']) state.knownPresent.add(reaction)
  const operations = []
  let failNewCount = true
  const message = {
    unreact: async (reaction) => operations.push(['remove', reaction]),
    react: async (reaction) => {
      operations.push(['add', reaction])
      if (reaction === 'new-count' && failNewCount) {
        failNewCount = false
        throw new Error('counter add failed')
      }
    },
  }

  await assert.rejects(reconcileActivityReactions(
    message, state, ['tools', 'new-count'],
    ['seen', 'tools', 'responding', 'old-count', 'new-count', 'newer-count'],
    ['old-count', 'new-count', 'newer-count']), /counter add failed/)
  assert.deepEqual([...state.knownPresent], ['seen', 'tools'])
  assert.deepEqual([...state.knownAbsent], ['old-count'])
  assert.deepEqual([...state.uncertainAdds], ['new-count'])

  await reconcileActivityReactions(
    message, state, ['responding', 'newer-count'],
    ['seen', 'tools', 'responding', 'old-count', 'new-count', 'newer-count'],
    ['old-count', 'new-count', 'newer-count'])
  assert.deepEqual(operations, [
    ['remove', 'old-count'],
    ['add', 'tools'],
    ['add', 'new-count'],
    ['remove', 'new-count'],
    ['add', 'responding'],
    ['add', 'newer-count'],
  ])
  assert.deepEqual([...state.knownPresent], ['seen', 'tools', 'responding', 'newer-count'])
  assert.deepEqual([...state.uncertainAdds], [])
})

test('ambiguous counter removal is re-added when that count becomes desired again', async () => {
  const state = createActivityReactionState()
  state.knownPresent.add('old-count')
  const remote = new Set(['old-count'])
  const operations = []
  let disconnect = true
  const message = {
    unreact: async (reaction) => {
      operations.push(['remove', reaction])
      remote.delete(reaction)
      if (disconnect) {
        disconnect = false
        throw new Error('transport disconnected before the removal acknowledgement')
      }
    },
    react: async (reaction) => {
      operations.push(['add', reaction])
      if (remote.has(reaction)) {
        throw new CloakActionError(
          Op.UPDATE_MESSAGE_REACTIONS, -6, 'already reacted')
      }
      remote.add(reaction)
    },
  }

  await assert.rejects(reconcileActivityReactions(
    message, state, ['new-count'], ['old-count', 'new-count'],
    ['old-count', 'new-count']), /transport disconnected/)
  assert.deepEqual([...state.knownPresent], [])
  assert.deepEqual([...state.uncertainRemovals], ['old-count'])
  assert.deepEqual([...remote], [])

  await reconcileActivityReactions(
    message, state, ['old-count'], ['old-count', 'new-count'],
    ['old-count', 'new-count'])
  assert.deepEqual(operations, [
    ['remove', 'old-count'],
    ['add', 'old-count'],
  ])
  assert.deepEqual([...remote], ['old-count'])
  assert.deepEqual([...state.knownPresent], ['old-count'])
  assert.deepEqual([...state.uncertainRemovals], [])
})

test('partial multi-add retries only the uncheckpointed reaction', async () => {
  const state = createActivityReactionState()
  const operations = []
  let throttled = false
  const message = {
    unreact: async () => assert.fail('no counter should be removed'),
    react: async (reaction) => {
      operations.push(reaction)
      if (reaction === 'delay' && !throttled) {
        throttled = true
        throw new CloakActionError(
          Op.UPDATE_MESSAGE_REACTIONS, -9, 'rate limited (bot reaction throttle)')
      }
    },
  }
  await assert.rejects(
    reconcileActivityReactions(message, state, ['thinking', 'delay'], [], []),
    (reason) => reason instanceof CloakActionError && reason.code === -9)
  assert.deepEqual([...state.knownPresent], ['thinking'])
  assert.deepEqual([...state.uncertainAdds], ['delay'])

  operations.length = 0
  await reconcileActivityReactions(message, state, ['thinking', 'delay'], [], [])
  assert.deepEqual(operations, ['delay'])
  assert.deepEqual([...state.knownPresent], ['thinking', 'delay'])
  assert.deepEqual([...state.uncertainAdds], [])
})

test('an ambiguous phase add still accumulates after the desired phase changes', async () => {
  const state = createActivityReactionState()
  const remote = new Set()
  const operations = []
  let disconnect = true
  const message = {
    unreact: async () => assert.fail('accumulated phases must not be removed'),
    react: async (reaction) => {
      operations.push(reaction)
      if (remote.has(reaction)) {
        throw new CloakActionError(
          Op.UPDATE_MESSAGE_REACTIONS, -6, 'already reacted')
      }
      remote.add(reaction)
      if (reaction === 'thinking' && disconnect) {
        disconnect = false
        throw new Error('transport disconnected before the add acknowledgement')
      }
    },
  }

  await assert.rejects(
    reconcileActivityReactions(message, state, ['thinking'], [], []),
    /transport disconnected/)
  assert.deepEqual([...state.uncertainAdds], ['thinking'])
  assert.deepEqual([...remote], ['thinking'])

  await reconcileActivityReactions(message, state, ['tools'], [], [])
  assert.deepEqual(operations, ['thinking', 'thinking', 'tools'])
  assert.deepEqual([...remote], ['thinking', 'tools'])
  assert.deepEqual([...state.knownPresent], ['thinking', 'tools'])
  assert.deepEqual([...state.uncertainAdds], [])
})

test('unknown recovered cleanup checkpoints progress and resumes at the remaining ID', async () => {
  const ids = resolveActivityReactionIds(activityEmojiCatalog())
  const state = createActivityReactionState(true)
  const counters = activityCounterReactionCleanupIds(ids)
  const operations = []
  let throttled = false
  const message = {
    unreact: async (reaction) => {
      operations.push(['remove', reaction])
      if (reaction === ids['3️⃣'] && !throttled) {
        throttled = true
        throw new CloakActionError(
          Op.UPDATE_MESSAGE_REACTIONS, -9, 'rate limited (bot reaction throttle)')
      }
    },
    react: async (reaction) => operations.push(['add', reaction]),
  }
  await assert.rejects(reconcileActivityReactions(
    message, state, [ids['🧠'], ids['2️⃣']], activityReactionCleanupIds(ids), counters),
  (reason) => reason instanceof CloakActionError && reason.code === -9)
  assert.deepEqual(operations.slice(0, 3), [
    ['remove', ids['1️⃣']],
    ['remove', ids['3️⃣']],
  ])
  assert.equal(state.knownAbsent.has(ids['1️⃣']), true)
  assert.equal(state.uncertainRemovals.has(ids['3️⃣']), true)

  operations.length = 0
  await reconcileActivityReactions(
    message, state, [ids['🧠'], ids['2️⃣']], activityReactionCleanupIds(ids), counters)
  assert.deepEqual(operations[0], ['remove', ids['3️⃣']])
  assert.equal(operations.some(([, reaction]) => reaction === ids['1️⃣']), false)
  assert.deepEqual([...state.knownPresent], [ids['🧠'], ids['2️⃣']])
  assert.deepEqual([...state.uncertainRemovals], [])
  assert.equal(state.recovered, true)
})

test('recovered terminal cleanup covers reserved IDs and checkpoints converged removals', async () => {
  const state = createActivityReactionState(true)
  state.knownPresent.add('known')
  state.uncertainAdds.add('possibly-added')
  state.uncertainRemovals.add('possibly-removed')
  const removed = []
  await reconcileActivityReactions({
    unreact: async (reaction) => {
      removed.push(reaction)
      const code = reaction === 'known' ? -3 : reaction === 'mapped' ? -7 : -5
      throw new CloakActionError(Op.UPDATE_MESSAGE_REACTIONS, code, 'already absent')
    },
    react: async () => assert.fail('terminal activity must not add reactions'),
  }, state, [], ['mapped', 'reserved'], [])
  assert.deepEqual(removed,
    ['known', 'possibly-added', 'possibly-removed', 'mapped', 'reserved'])
  assert.deepEqual([...state.knownPresent], [])
  assert.deepEqual([...state.knownAbsent],
    ['known', 'possibly-added', 'possibly-removed', 'mapped', 'reserved'])
  assert.deepEqual([...state.uncertainAdds], [])
  assert.deepEqual([...state.uncertainRemovals], [])
  assert.equal(state.recovered, false)
})

test('reaction add -6 converges but reaction add -5 remains retryable', async () => {
  const state = createActivityReactionState()
  await reconcileActivityReactions({
    unreact: async () => {},
    react: async () => {
      throw new CloakActionError(Op.UPDATE_MESSAGE_REACTIONS, -6, 'already reacted')
    },
  }, state, ['present'], [], [])
  assert.deepEqual([...state.knownPresent], ['present'])

  await assert.rejects(reconcileActivityReactions({
    unreact: async () => {},
    react: async () => {
      throw new CloakActionError(Op.UPDATE_MESSAGE_REACTIONS, -5, 'not found')
    },
  }, state, ['present', 'missing'], [], []),
  (reason) => reason instanceof CloakActionError && reason.code === -5)
  assert.equal(state.knownPresent.has('missing'), false)
  assert.equal(state.uncertainAdds.has('missing'), true)
})

test('message redelivery preserves unknown and partial reaction progress', () => {
  const message = {
    isDM: false, messageId: 'message', serverId: 'server', channelId: 'channel',
    authorId: 'user', createdAt: null,
  }
  const initial = activityMessageCacheEntry(message, null, true)
  initial.reactions.knownAbsent.add('already-removed')
  initial.reactions.uncertainAdds.add('possibly-added')
  const redelivered = activityMessageCacheEntry(
    { ...message, createdAt: new Date() }, initial)
  assert.equal(redelivered.reactions, initial.reactions)
  assert.equal(redelivered.reactions.recovered, true)
  assert.deepEqual([...redelivered.reactions.knownAbsent], ['already-removed'])
  assert.deepEqual([...redelivered.reactions.uncertainAdds], ['possibly-added'])
  assert.equal(sameActivityMessageIdentity(message, redelivered.message), true)
  assert.equal(sameActivityMessageIdentity(message,
    { ...redelivered.message, authorId: 'other' }), false)
  assert.equal(sameActivityMessageIdentity(message,
    { ...redelivered.message, channelId: 'other' }), false)
  const collided = activityMessageCacheEntry(
    { ...message, authorId: 'other' }, initial)
  assert.notEqual(collided.reactions, initial.reactions)
  assert.equal(collided.reactions.recovered, false)
})

test('activity message reuse requires exact identity and an actionable timestamp', () => {
  const command = {
    activityId: 'activity', conversationKind: 'group',
    scopeId: 'server', conversationId: 'channel',
    messageId: 'message', userId: 'user', phase: 'thinking',
    isProviderDelayed: false, activeSubagentCount: 0,
  }
  const valid = {
    isDM: false, messageId: 'message', serverId: 'server', channelId: 'channel',
    authorId: 'user', createdAt: new Date('2026-01-02T03:04:05Z'),
  }
  assert.equal(reusableActivityMessage(command, valid), true)
  assert.equal(reusableActivityMessage(command, { ...valid, channelId: 'other' }), false)
  assert.equal(reusableActivityMessage(command, { ...valid, createdAt: null }), false)

  assert.equal(selectActivityHistoryMessage(command, [valid]), valid)
  assert.throws(() => selectActivityHistoryMessage(command, [{ ...valid, channelId: 'other' }]),
    (reason) => reason.retryable === false && /could not find/.test(reason.message))
  assert.throws(() => selectActivityHistoryMessage(command, [{ ...valid, createdAt: null }]),
    (reason) => reason.retryable === false && /actionable timestamp/.test(reason.message))
})

test('inbound envelope preserves opaque ids and direct-message topology', () => {
  const event = inboundEnvelope({ content: 'hello', authorId: 'user', authorName: 'User',
    messageId: 'message', serverId: null, channelId: 'dm', isDM: true,
    createdAt: new Date('2026-01-02T03:04:05Z') })
  assert.deepEqual(event, { type: 'inbound', eventKey: 'message:message', kind: 'message',
    messageId: 'message', scopeId: null, conversationId: 'dm', threadId: null,
    conversationKind: 'direct', userId: 'user', userDisplayName: 'User', content: 'hello',
    occurredAt: '2026-01-02T03:04:05.000Z', groupId: null,
    repliedTo: null, mentions: [], attachments: [] })
  assert.throws(() => inboundEnvelope({ content: ' ', authorId: 'user', authorName: '',
    messageId: 'message', serverId: null, channelId: 'dm', isDM: true,
    createdAt: null }), /content is empty/)
  assert.throws(() => inboundEnvelope({ content: 'hello', authorId: 'user', authorName: '',
    messageId: 'message', serverId: 'unexpected', channelId: 'dm', isDM: true,
    createdAt: null }), /message identity/)
  assert.throws(() => inboundEnvelope({ content: 'hello', authorId: 'user', authorName: '',
    messageId: 'x'.repeat(493), serverId: null, channelId: 'dm', isDM: true,
    createdAt: null }), /message identity/)
})

test('native Cloak threads map to one bounded parent and child address', () => {
  const event = inboundEnvelope({
    content: 'hello', authorId: 'user', authorName: 'User', messageId: 'message',
    serverId: 'server', channelId: 'thread', isDM: false, threadId: 'thread',
    threadParentId: 'parent', createdAt: new Date('2026-01-02T03:04:05Z'),
  }, 'group')
  assert.equal(event.conversationId, 'parent')
  assert.equal(event.threadId, 'thread')
  assert.throws(() => inboundEnvelope({
    content: 'hello', authorId: 'user', authorName: 'User', messageId: 'message',
    serverId: 'server', channelId: 'thread', isDM: false, threadId: 'thread',
    threadParentId: null,
  }, 'group'), /complete native message address/)
  try {
    inboundEnvelope({
      content: 'hello', authorId: 'user', authorName: 'User', messageId: 'message',
      serverId: 'server', channelId: 'thread', isDM: false, threadId: 'thread',
      threadParentId: null, createdAt: null,
    }, 'group')
    assert.fail('expected an invalid address')
  } catch (reason) {
    assert.equal(reason.dropReason, 'invalid_native_address')
  }
})

test('native Cloak forum posts map to the provider-neutral child address', () => {
  const event = inboundEnvelope({
    content: 'forum reply', authorId: 'user', authorName: 'User', messageId: 'message',
    serverId: 'server', channelId: 'post', isDM: false,
    threadId: null, threadParentId: null, postId: 'post', forumChannelId: 'forum',
    starter: false, createdAt: new Date('2026-09-02T12:00:00Z'),
  }, 'group')
  assert.equal(event.scopeId, 'server')
  assert.equal(event.conversationId, 'forum')
  assert.equal(event.threadId, 'post')
  assert.throws(() => inboundEnvelope({
    content: 'bad', authorId: 'user', messageId: 'message', serverId: 'server',
    channelId: 'post', isDM: false, threadId: 'thread', threadParentId: 'parent',
    postId: 'post', forumChannelId: 'forum',
  }, null), /complete native message address/)
})

test('a refused message becomes a content-free rejection the server can answer', () => {
  const msg = {
    authorId: 'user', authorName: 'User', messageId: 'message', serverId: 'server', channelId: 'channel', isDM: false,
    threadId: null, threadParentId: null, createdAt: null, content: 'secret text',
    attachments: Array.from({ length: 9 }, (_, index) => ({ fileId: `file-${index}`, name: `${index}.txt` })),
  }
  assert.throws(() => inboundEnvelope(msg, null), reason => reason.dropReason === 'too_many_attachments')
  const rejection = rejectionEnvelope(msg, 'group', 'too_many_files')
  assert.equal(rejection.kind, 'command')
  assert.equal(rejection.commandName, REJECTED_COMMAND)
  assert.equal(rejection.content, 'too_many_files')
  assert.equal(rejection.eventKey, 'message:message')
  assert.equal(rejection.userId, 'user')
  assert.deepEqual(rejection.attachments, [])
  assert.equal(JSON.stringify(rejection).includes('secret'), false)
})

test('inbound content is bounded after native attachment references are removed', () => {
  const base = {
    authorId: 'user', authorName: 'User', messageId: 'message', serverId: 'server',
    channelId: 'channel', isDM: false, threadId: null, threadParentId: null,
    createdAt: null,
  }
  // A longer message is not dropped: it arrives cut, ending with the note that says so.
  const long = inboundEnvelope({ ...base, content: 'x'.repeat(20_001) }, null).content
  assert.equal(long.length, 20_000)
  assert.ok(long.endsWith(INBOUND_CONTENT_CUT_NOTE))
  assert.equal(long.slice(0, -INBOUND_CONTENT_CUT_NOTE.length), 'x'.repeat(20_000 - INBOUND_CONTENT_CUT_NOTE.length))
  // The cut never splits a surrogate pair.
  const emoji = inboundEnvelope({ ...base, content: 'x'.repeat(20_000 - INBOUND_CONTENT_CUT_NOTE.length - 1) + '😀'.repeat(200) }, null).content
  assert.equal(emoji, 'x'.repeat(20_000 - INBOUND_CONTENT_CUT_NOTE.length - 1) + INBOUND_CONTENT_CUT_NOTE)
  // An edit to a long text is cut the same way.
  assert.ok(messageMutationEnvelope({ messageId: 'message', serverId: 'server', channelId: 'channel', content: 'y'.repeat(30_000) },
    'edit', 'observation').content.endsWith(INBOUND_CONTENT_CUT_NOTE))
  assert.equal(inboundEnvelope({ ...base, content: 'x'.repeat(20_000) }, null).content.length,
    20_000)
  const attachment = { fileId: '123e4567-e89b-12d3-a456-426614174000', name: 'report.pdf' }
  const event = inboundEnvelope({ ...base,
    content: `please inspect [file:${attachment.fileId}:${attachment.name}]`,
    attachments: [attachment],
  }, null)
  assert.equal(event.content, 'please inspect')
  assert.deepEqual(event.attachments, [{ nativeId: attachment.fileId,
    fileName: 'report.pdf', kind: 'file', mediaType: null }])
})

test('native Cloak thread parents use the SDK index fallback and still fail closed', () => {
  const message = {
    content: 'hello', authorId: 'user', authorName: 'User', messageId: 'message',
    serverId: 'server', channelId: 'thread', isDM: false, threadId: 'thread',
    threadParentId: null, createdAt: null,
  }
  const resolved = resolveThreadParent(message, {
    threadParent: (threadId) => threadId === 'thread' ? 'parent' : undefined,
  })
  assert.equal(inboundEnvelope(resolved, null).conversationId, 'parent')
  assert.throws(() => inboundEnvelope(resolveThreadParent(message, {
    threadParent: () => undefined,
  }), null), /complete native message address/)
})

test('thread activity recovery selects only fresh messages at the authoritative timestamp', () => {
  const activeAt = new Date('2026-09-01T03:00:00Z')
  const messages = [
    { messageId: 'old', createdAt: new Date('2026-09-01T02:59:50Z') },
    { messageId: 'current', createdAt: new Date('2026-09-01T03:00:00Z') },
    { messageId: 'same-burst', createdAt: new Date('2026-09-01T03:00:01Z') },
    { messageId: 'future', createdAt: new Date('2026-09-01T03:00:10Z') },
  ]
  assert.deepEqual(selectThreadRecoveryMessages(
    messages, { lastActiveAt: activeAt }, activeAt.getTime() + 5_000)
    .map((message) => message.messageId), ['current', 'same-burst'])
  assert.deepEqual(selectThreadRecoveryMessages(
    messages, { lastActiveAt: activeAt }, activeAt.getTime() + 60_001), [])
  assert.deepEqual(selectThreadRecoveryMessages(messages, {}, activeAt.getTime()), [])
})

test('outbound Cloak threads use the SDK thread target on the parent channel', () => {
  assert.deepEqual(groupSendOptions({ groupId: 'group-id', threadId: 'thread-id' }), {
    groupId: 'group-id', threadId: 'thread-id',
  })
  assert.deepEqual(groupSendOptions({ groupId: null, threadId: 'thread-id' }), {
    threadId: 'thread-id',
  })
  assert.deepEqual(groupSendOptions(
    { groupId: 'group-id', threadId: 'post-id' }, null, 'post'), {
    groupId: 'group-id', postId: 'post-id',
  })
  assert.equal(groupSendOptions({ groupId: null, threadId: null }), undefined)
})

test('subconversation routing resolves SDK post indexes and authoritative parent types', async () => {
  const command = { scopeId: 'server', conversationId: 'forum', threadId: 'post' }
  assert.equal(await resolveSubconversationKind(command, {
    postParent: () => 'forum', threadParent: () => undefined,
  }), 'post')
  assert.equal(await resolveSubconversationKind({ ...command, conversationId: 'text' }, {
    postParent: () => undefined, threadParent: () => undefined,
    getChannel: () => undefined,
    fetchChannels: async () => [{ id: 'text', type: 0 }],
  }), 'thread')
  await assert.rejects(resolveSubconversationKind(command, {
    postParent: () => undefined, threadParent: () => undefined,
    getChannel: () => ({ id: 'forum', type: 2 }),
  }), /could not resolve/)
})

test('native replies and mentions are emitted only on the first outbound part', () => {
  const userId = '123e4567-e89b-12d3-a456-426614174000'
  const command = {
    deliveryId: 'delivery', content: 'answer', conversationKind: 'group',
    scopeId: 'server', conversationId: 'channel', threadId: null,
    targetUserId: null, groupId: 'group',
    replyTo: { messageId: 'message', userId,
      occurredAt: '2026-09-01T12:00:00.000Z' },
    mentions: [{ kind: 'user', nativeId: userId }],
  }
  const native = nativeSendProjection(command)
  assert.equal(native.content, `&lt;@${userId.replaceAll('-', '')}&gt; answer`)
  assert.deepEqual(native.mentions, [{ userId }])
  assert.equal(native.replyTo.messageId, 'message')
  assert.equal(native.replyTo.authorId, userId)
  assert.deepEqual(groupSendOptions(command, native), {
    groupId: 'group', mentions: [{ userId }], replyTo: native.replyTo,
  })
  assert.deepEqual(groupSendOptions(command, null), { groupId: 'group' })
})

test('semantic turn presentations map to encrypted Cloak cards without truncating the answer', () => {
  const command = {
    deliveryId: 'delivery-card', content: 'Complete answer with detail',
    conversationKind: 'group',
    scopeId: 'server', conversationId: 'channel', threadId: null,
    targetUserId: null, groupId: 'group', replyTo: null, mentions: [], attachments: [],
    presentation: {
      kind: 'turn_result', title: 'Harness response', summary: 'Complete answer',
      tone: 'success', footer: null,
      sections: [
        { kind: 'reasoning', heading: 'Thinking', content: '🧠'.repeat(1_500),
          collapsible: true, initiallyExpanded: false, truncated: false },
        { kind: 'answer', heading: 'Response', content: 'Complete answer with detail',
          collapsible: false, initiallyExpanded: true, truncated: false },
      ],
      metrics: [{ label: 'Context', current: 1_200, maximum: 8_000, unit: 'tokens' }],
      question: null,
    },
  }
  const card = cloakCardProjection(command)
  assert.equal(card.content, 'Complete answer with detail')
  assert.equal(card.embed.title, 'Harness response')
  assert.equal(card.embed.color, '#22c55e')
  assert.ok(card.embed.description.startsWith('Thinking\n'))
  assert.ok(card.embed.description.endsWith(
    '…\n\nResponse\nComplete answer with detail'))
  assert.equal(Buffer.from(card.embed.description).toString(), card.embed.description)
  assert.ok(card.embed.description.length <= 2_048)
  assert.equal(card.embed.footer.text, 'Context: 1,200 / 8,000 tokens (15%)')
  assert.equal(card.groupId, 'group')

  const update = cloakCardProjection({
    ...command,
    content: 'Still working through the requested checks.',
    presentation: {
      ...command.presentation,
      kind: 'turn_update',
      title: 'Harness update',
      summary: 'Still working through the requested checks.',
      tone: 'informational',
      sections: [{
        kind: 'answer', heading: 'Update',
        content: 'Still working through the requested checks.',
        collapsible: false, initiallyExpanded: true, truncated: false,
      }],
      metrics: [],
    },
  })
  assert.equal(update.content, 'Still working through the requested checks.')
  assert.equal(update.embed.title, 'Harness update')
  assert.equal(update.embed.color, '#3b82f6')
})

const questionCommand = (question) => ({
    deliveryId: 'delivery-question', content: 'Which environments?',
    conversationKind: 'group', scopeId: 'server', conversationId: 'channel',
    threadId: null, targetUserId: null, groupId: null, replyTo: null,
    mentions: [], attachments: [],
    presentation: {
      kind: 'question', title: 'Harness question', summary: 'Which environments?',
      tone: 'informational', footer: 'Context utilization unavailable', sections: [],
      metrics: [],
      question: {
        id: 'question-1', prompt: 'Which environments should I deploy?',
        allowMultiple: true, allowCustomResponse: true,
        choices: [
          { id: '1', label: 'Staging', description: 'Internal validation' },
          { id: '2', label: 'Production', description: null },
        ],
        ...question,
      },
    },
})

test('semantic questions render numbered multi-select and the way to answer in one\'s own words', () => {
  const card = cloakCardProjection(questionCommand())
  assert.match(card.embed.description, /1\. Staging — Internal validation/)
  assert.match(card.embed.description, /Answer with one or more numbers separated by commas as the next message here, or reply to this message in your own words\.$/)
  assert.equal(card.embed.footer.text, 'Context utilization unavailable')
  assert.equal(card.components[0].components[0].type, 'select')
  assert.equal(card.components[0].components[0].customId,
    'harness:q:many:question-1')
  assert.equal(card.components[0].components[0].maxValues, 2)
  assert.deepEqual(card.components[0].components[0].options.map((choice) => choice.value),
    ['1', '2'])
  assert.deepEqual(card.components[1].components.map((button) => [button.label, button.customId]),
    [['Type an answer', 'harness:q:custom:question-1']])
})

test('a question without choices takes a typed answer, one of several can be skipped, a closed one neither', () => {
  const open = cloakCardProjection(questionCommand({ choices: [], allowSkip: true }))
  assert.match(open.embed.description, /Reply to this message with your answer, or use the button below\.$/)
  assert.deepEqual(open.components.map((row) => row.components.map((button) => [button.type, button.label, button.customId])),
    [[['button', 'Type an answer', 'harness:q:custom:question-1'], ['button', 'Skip', 'harness:q:skip:question-1']]])
  // An MCP or device question takes only its own choices.
  const closed = cloakCardProjection(questionCommand({ allowMultiple: false, allowCustomResponse: false }))
  assert.match(closed.embed.description, /Answer with one number as the next message here, or as a reply to this message\.$/)
  assert.equal(closed.components.length, 1)
  for (const invalid of [{ choices: [], allowCustomResponse: false }, { choices: [{ id: '1', label: 'Only', description: null }] }, { allowSkip: 'yes' }])
    assert.throws(() => cloakCardProjection(questionCommand(invalid)), /Invalid Cloak semantic question/)
})

test('Cloak interactions become ordinary durable replies without losing post routing', () => {
  const direct = interactionInboundEnvelope({
    id: 'click-1', messageId: 'card-1', userId: 'user', serverId: null,
    channelId: 'dm', threadId: null, postId: null,
    createdAt: new Date('2026-09-02T12:00:00Z'),
  }, '2', { messageLocation: () => undefined })
  assert.equal(direct.conversationKind, 'direct')
  assert.equal(direct.conversationId, 'dm')
  assert.equal(direct.content, '2')
  const post = interactionInboundEnvelope({
    id: 'click-2', messageId: 'card-2', userId: 'user', serverId: 'server',
    channelId: 'post', threadId: null, postId: 'post',
    createdAt: null,
  }, '1, 2', {
    postParent: () => 'forum',
    messageLocation: () => ({ groupId: 'group' }),
  })
  assert.equal(post.conversationId, 'forum')
  assert.equal(post.threadId, 'post')
  assert.equal(post.groupId, 'group')
  assert.throws(() => interactionInboundEnvelope({
    id: 'click-3', messageId: 'card-3', userId: 'user', serverId: 'server',
    channelId: 'post', threadId: null, postId: 'post', createdAt: null,
  }, '1', { postParent: () => undefined }), /complete interaction address/)
})

test('Cloak question interactions carry their durable question identity and explicit parent', () => {
  const questionId = 'a4827c9a-57b0-40ed-8fb0-070655932481'
  const interaction = { id: 'click', messageId: 'card', userId: 'user', serverId: 'server',
    channelId: 'post', threadId: null, postId: 'post', parentChannelId: 'forum',
    createdAt: null, customId: `harness:q:one:${questionId}` }
  const event = interactionInboundEnvelope(interaction, '1', {})
  assert.equal(event.questionId, questionId)
  assert.equal(event.conversationId, 'forum')
  assert.equal(event.threadId, 'post')
  for (const customId of ['harness:q:one:invalid', `other:${questionId}`, `harness:q:custom:${questionId}`])
    assert.throws(() => interactionInboundEnvelope({ ...interaction, customId }, '1', {}),
      /question identity/)
})

test('Cloak ask_user answers carry the 32-digit question identity Core gives their cards', () => {
  // AskUserTool.QuestionId: the tool execution for the first question, a derived name (version 5) for the others.
  const questionId = 'a4827c9a57b040ed8fb0070655932481'
  const interaction = { id: 'click', messageId: 'card', userId: 'user', serverId: 'server',
    channelId: 'channel', threadId: null, postId: null, createdAt: null }
  for (const kind of ['one', 'many', 'modal', 'skip'])
    for (const id of [questionId, 'a4827c9a57b050ed8fb0070655932481'])
      assert.equal(interactionInboundEnvelope(
        { ...interaction, customId: `harness:q:${kind}:${id}` }, '1', {}).questionId, id)
  for (const malformed of [`${questionId}0`, questionId.slice(1), `${questionId.slice(0, 31)}g`,
    'a4827c9a57b040ed8fb0-070655932481', 'a4827c9a57b090ed8fb0070655932481'])
    assert.throws(() => interactionInboundEnvelope(
      { ...interaction, customId: `harness:q:one:${malformed}` }, '1', {}), /question identity/)
})

test('point message reads recover exact question cards without scanning a bounded recent page', async () => {
  const interaction = { id: 'click', messageId: 'old-card', userId: 'peer', serverId: null,
    channelId: 'dm', threadId: null, postId: null }
  const card = { messageId: 'old-card', authorId: 'bot', card: { components: [{ type: 'row',
    components: [{ type: 'select', customId: 'harness:q:one:q1' }] }] } }
  let calls = 0
  assert.equal(await fetchQuestionCard(interaction, { user: { id: 'bot' },
    capabilities: () => ({ fetchMessage: true }), async fetchMessage(...args) {
      calls++; assert.deepEqual(args, [null, 'dm', 'old-card']); return card
    },
  }), card)
  assert.equal(calls, 1)
  assert.equal(await fetchQuestionCard(interaction, { user: { id: 'bot' },
    capabilities: () => ({ fetchMessage: true }),
    fetchMessage: async () => ({ ...card, authorId: 'other' }),
  }), null)
})

test('cold DM point reads initialize the public read-only peer route once without retrying other errors', async () => {
  const interaction = { id: 'click', messageId: 'old-card', userId: 'peer', serverId: null,
    channelId: 'dm', threadId: null, postId: null }
  const card = { messageId: 'old-card', authorId: 'bot', card: { components: [{ type: 'row',
    components: [{ type: 'select', customId: 'harness:q:one:q1' }] }] } }
  let points = 0
  let initialized = 0
  const client = { user: { id: 'bot' }, capabilities: () => ({ fetchMessage: true }),
    async fetchMessage() {
      points++
      if (!initialized) throw new Error('[cloak-sdk] fetchMessage: the peer of dm dm is unknown to this session; send or receive in it first')
      return card
    },
    async fetchDmMessages(peer, options) {
      initialized++; assert.equal(peer, 'peer'); assert.deepEqual(options, { limit: 1 }); return []
    },
  }
  assert.equal(await fetchQuestionCard(interaction, client), card)
  assert.equal(points, 2)
  assert.equal(initialized, 1)
  await assert.rejects(fetchQuestionCard(interaction, { ...client,
    fetchMessage: async () => { throw new Error('Network unavailable') },
  }), /Network unavailable/)
  assert.equal(initialized, 1)
})

test('failed question recovery can retry on a later click while in-flight and negative reads stay coalesced', async () => {
  const interaction = { id: 'click', messageId: 'card', userId: 'peer', serverId: null,
    channelId: 'dm', threadId: null, postId: null }
  const card = { messageId: 'card', authorId: 'bot', card: { components: [{ type: 'row',
    components: [{ type: 'select', customId: 'harness:q:one:q1' }] }] } }
  const errors = []
  const cards = new Map()
  const state = { cards, attempts: new Set(), pending: new Map(),
    remember: (message) => cards.set(message.messageId, message), onError: (error) => errors.push(error) }
  let calls = 0
  let fail
  const client = { user: { id: 'bot' }, capabilities: () => ({ fetchMessage: true }),
    fetchMessage: () => { calls++; return new Promise((resolve, reject) => { fail = reject }) } }
  const first = recoverQuestionCardWithCache(interaction, client, state)
  const concurrent = recoverQuestionCardWithCache(interaction, client, state)
  assert.equal(calls, 1)
  fail(new Error('Temporary read failure'))
  assert.deepEqual(await Promise.all([first, concurrent]), [null, null])
  assert.equal(state.pending.size, 0)
  assert.equal(state.attempts.size, 0)
  assert.equal(errors.length, 1)
  client.fetchMessage = async () => { calls++; return card }
  assert.equal(await recoverQuestionCardWithCache(interaction, client, state), card)
  assert.equal(await recoverQuestionCardWithCache(interaction, client, state), card)
  assert.equal(calls, 2)
  cards.clear(); state.attempts.clear()
  client.fetchMessage = async () => { calls++; return { ...card, authorId: 'other' } }
  assert.equal(await recoverQuestionCardWithCache(interaction, client, state), null)
  assert.equal(await recoverQuestionCardWithCache(interaction, client, state), null)
  assert.equal(calls, 3)
})

test('missing point-read question cards are cached as absent, not mistaken for failed reads', async () => {
  const interaction = { messageId: 'gone', userId: 'peer', serverId: null,
    channelId: 'dm', threadId: null, postId: null }
  let reads = 0
  const state = { cards: new Map(), attempts: new Set(), pending: new Map(),
    remember: () => assert.fail('No card exists'), onError: () => assert.fail('Missing is not a failed read') }
  const client = { user: { id: 'bot' }, capabilities: () => ({ fetchMessage: true }),
    async fetchMessage() { reads++; throw new CloakActionError(804, -5, 'No such message') } }
  assert.equal(await recoverQuestionCardWithCache(interaction, client, state), null)
  assert.equal(await recoverQuestionCardWithCache(interaction, client, state), null)
  assert.equal(reads, 1)
})

test('question recovery bounds distinct in-flight reads without caching overload', async () => {
  const errors = []
  const state = { cards: new Map(), attempts: new Set(),
    pending: new Map(Array.from({ length: 16 }, (_, index) => [`pending-${index}`, Promise.resolve(null)])),
    remember: () => {}, onError: (error) => errors.push(error) }
  const interaction = { messageId: 'new-card', userId: 'peer', serverId: null,
    channelId: 'dm', threadId: null, postId: null }
  const client = { user: { id: 'bot' }, capabilities: () => ({ fetchMessage: true }),
    fetchMessage: () => assert.fail('Overload must not start another SDK read') }
  assert.equal(await recoverQuestionCardWithCache(interaction, client, state), null)
  assert.equal(state.attempts.has('new-card'), false)
  assert.match(errors[0], /busy/)
})

test('bounded serial command queue rejects undispatched overload and survives failed work', async () => {
  assert.throws(() => createBoundedSerialQueue(0), /queue limit/)
  const queue = createBoundedSerialQueue(2)
  const order = []
  let finish
  const first = queue.run(() => new Promise((resolve) => { order.push('first'); finish = resolve }))
  const second = queue.run(async () => { order.push('second'); throw new Error('Operation failed') })
  await assert.rejects(queue.run(() => assert.fail('Overloaded work was never accepted')),
    (error) => error.retryable === true && /not dispatched/.test(error.message))
  assert.deepEqual(order, ['first'])
  finish('done')
  assert.equal(await first, 'done')
  await assert.rejects(second, /Operation failed/)
  assert.equal(await queue.run(async () => { order.push('third'); return 3 }), 3)
  assert.deepEqual(order, ['first', 'second', 'third'])
})

test('queued transient typing keeps only the latest accepted desired state without merging operation receipts', async () => {
  const queue = createBoundedSerialQueue(4)
  let finish
  const blocker = queue.run(() => new Promise((resolve) => { finish = resolve }))
  const sdkCalls = []
  const results = []
  const typing = (indicatorId, stateId, isTyping) => queue.run(async () => {
    sdkCalls.push([stateId, isTyping]); results.push([indicatorId, 'applied'])
  }, { key: stateId, superseded: () => results.push([indicatorId, 'superseded']) })
  const stale = typing('call-1', 'turn-a', true)
  const latest = typing('call-2', 'turn-a', false)
  const independent = typing('call-3', 'turn-b', true)
  // Refused work must not supersede an already admitted desired state.
  await assert.rejects(typing('refused', 'turn-a', true), /queue is full/)
  finish()
  await Promise.all([blocker, stale, latest, independent])
  assert.deepEqual(sdkCalls, [['turn-a', false], ['turn-b', true]])
  assert.deepEqual(results, [['call-1', 'superseded'], ['call-2', 'applied'], ['call-3', 'applied']])
  await typing('call-4', 'turn-a', true)
  assert.deepEqual(sdkCalls.at(-1), ['turn-a', true])
})

test('activity recovery uses exact message lookup when advertised and propagates denied reads', async () => {
  const command = sendFixture({ messageId: 'old' })
  const message = receiptFixture({ messageId: 'old' })
  const client = { capabilities: () => ({ fetchMessage: true }), async fetchMessage(...args) {
    assert.deepEqual(args, ['server', 'channel', 'old']); return message
  } }
  assert.deepEqual(await fetchActivityMessages(command, client, 'post'), [message])
  assert.deepEqual(await fetchActivityMessages(command, { ...client,
    fetchMessage: async () => { throw new CloakActionError(804, -5, 'Not found') },
  }), [])
  await assert.rejects(fetchActivityMessages(command, { ...client,
    fetchMessage: async () => { throw new CloakActionError(804, -4, 'Denied') },
  }), /Denied/)
})

test('container recovery preserves actionable parent-addressed history despite SDK point-read capability', async () => {
  const message = receiptFixture({ channelId: 'post', postId: 'post', forumChannelId: 'channel' })
  const client = { capabilities: () => ({ fetchMessage: true }),
    async fetchMessage() { assert.fail('SDK 0.7.1 container point read has invalid parent routing') },
    async fetchMessages(server, channel, options) {
      assert.deepEqual([server, channel, options.postId], ['server', 'channel', 'post'])
      return [message]
    },
  }
  assert.deepEqual(await fetchActivityMessages(sendFixture({ threadId: 'post' }), client, 'post'), [message])
})

test('Cloak question selections use readable labels with numeric fallback after restart', () => {
  const message = { card: { components: [{ type: 'row', components: [{
    type: 'select', customId: 'harness:q:many:q1', options: [
      { label: 'Staging', value: '1' }, { label: 'Production', value: '2' },
    ],
  }] }] } }
  assert.equal(questionSelectionContent(['2'], 'harness:q:many:q1', message),
    'Production')
  assert.equal(questionSelectionContent(['1', '2'], 'harness:q:many:q1', message),
    'Selected options: Staging; Production')
  assert.equal(questionSelectionContent(['2'], 'harness:q:many:q1'), '2')
})

test('question controls admit only the replied-to user when the own echo is known', () => {
  const directInteraction = { userId: 'peer' }
  assert.equal(questionInteractionAllowed(directInteraction, {
    isDM: true, repliedTo: null,
  }), true)
  assert.equal(questionInteractionAllowed({ userId: 'asked-user' }, {
    isDM: false, repliedTo: { authorId: 'asked-user' },
  }), true)
  assert.equal(questionInteractionAllowed({ userId: 'other-user' }, {
    isDM: false, repliedTo: { authorId: 'asked-user' },
  }), false)
  assert.equal(questionInteractionAllowed({ userId: 'other-user' }, {
    isDM: false, repliedTo: null,
  }), false)
  assert.equal(questionInteractionAllowed({ userId: 'allowed-by-core' }), true)
})

test('question cards recover by exact id from DM, channel, thread, and forum history', async () => {
  const question = {
    messageId: 'question-card', authorId: 'bot', isDM: false,
    card: { components: [{ type: 'row', components: [{
      type: 'select', customId: 'harness:q:one:q1', options: [],
    }] }] },
  }
  const calls = []
  const activeClient = {
    user: { id: 'bot' },
    fetchDmMessages: async (userId, options) => {
      calls.push(['dm', userId, options]); return [{ ...question, isDM: true }]
    },
    fetchMessages: async (serverId, channelId, options) => {
      calls.push(['server', serverId, channelId, options])
      return [{ ...question }, { ...question, messageId: 'other' }]
    },
    threadParent: () => 'text-parent',
    postParent: () => 'forum-parent',
  }
  const base = { messageId: 'question-card', userId: 'user',
    channelId: 'channel', threadId: null, postId: null }
  assert.equal((await fetchQuestionCard({ ...base, serverId: null }, activeClient))?.messageId,
    'question-card')
  assert.equal((await fetchQuestionCard({ ...base, serverId: 'server' }, activeClient))?.messageId,
    'question-card')
  assert.equal((await fetchQuestionCard({ ...base, serverId: 'server',
    channelId: 'thread', threadId: 'thread' }, activeClient))?.messageId, 'question-card')
  assert.equal((await fetchQuestionCard({ ...base, serverId: 'server',
    channelId: 'post', postId: 'post' }, activeClient))?.messageId, 'question-card')
  assert.deepEqual(calls, [
    ['dm', 'user', { limit: 100 }],
    ['server', 'server', 'channel', { limit: 100 }],
    ['server', 'server', 'text-parent', { limit: 100, threadId: 'thread' }],
    ['server', 'server', 'forum-parent', { limit: 100, postId: 'post' }],
  ])
  assert.equal(await fetchQuestionCard({ ...base, serverId: 'server',
    channelId: 'thread', threadId: 'thread' }, { ...activeClient,
    threadParent: () => undefined }), null)
  assert.equal(await fetchQuestionCard({ ...base, serverId: 'server' }, {
    ...activeClient, user: { id: 'different-bot' },
  }), null)
})

test('Cloak rich messages support DMs and child conversations and fall back for files or oversized answers', () => {
  const presentation = {
    kind: 'turn_result', title: 'Harness response', summary: 'Answer', tone: 'success',
    footer: null, metrics: [], question: null,
    sections: [{ kind: 'answer', heading: 'Response', content: 'Answer',
      collapsible: false, initiallyExpanded: true, truncated: false }],
  }
  const base = {
    deliveryId: 'delivery-fallback', content: 'Answer', conversationKind: 'group',
    scopeId: 'server', conversationId: 'channel', threadId: null,
    targetUserId: null, groupId: null, replyTo: null, mentions: [], attachments: [],
    presentation,
  }
  assert.equal(cloakCardProjection({ ...base, threadId: 'thread' }).threadId, 'thread')
  const post = cloakCardProjection({ ...base, threadId: 'post' }, null, 'post')
  assert.equal(post.postId, 'post')
  assert.equal('threadId' in post, false)
  const direct = cloakCardProjection({ ...base, conversationKind: 'direct', scopeId: null,
    targetUserId: 'user' })
  assert.equal(direct.content, 'Answer')
  assert.equal('groupId' in direct, false)
  assert.equal(cloakCardProjection({ ...base,
    attachments: [{ path: '/tmp/file', fileName: 'file', kind: 'file',
      mediaType: null, byteLength: 1 }] }), null)
  assert.equal(cloakCardProjection({ ...base, presentation: { ...presentation,
    sections: [{ ...presentation.sections[0], content: 'a'.repeat(2_049) }] } }), null)
  assert.equal(cloakCardProjection({ ...base, presentation: { ...presentation,
    sections: [{ ...presentation.sections[0], content: '\u0001'.repeat(2_039) }] } }), null)
  assert.equal(canSendServerCard({ permissions: () => undefined }, 'server'), true)
  assert.equal(canSendServerCard({ permissions: () => ({ embed_link: false }),
    can: () => false }, 'server'), false)
  assert.equal(canSendServerCard({ permissions: () => ({ embed_link: true }),
    can: () => true }, 'server'), true)
})

test('inbound native reply, mention, and attachment metadata stay structured', () => {
  const fileId = '123e4567-e89b-12d3-a456-426614174000'
  const event = inboundEnvelope({
    content: `look <@bot> [file:${fileId}:image.png]`,
    authorId: 'user', authorName: 'User', messageId: 'message',
    serverId: 'server', channelId: 'channel', isDM: false,
    threadId: null, threadParentId: null,
    createdAt: new Date('2026-09-01T12:01:00Z'),
    repliedTo: { messageId: 'prior', authorId: 'other', content: 'context',
      createdAt: new Date('2026-09-01T12:00:00Z') },
    mentions: { userIds: ['bot'], names: [], everyone: false, here: true },
    attachments: [{ fileId, name: 'image.png' }],
  }, 'group')
  assert.equal(event.content, 'look <@bot>')
  assert.deepEqual(event.repliedTo, { messageId: 'prior', userId: 'other',
    occurredAt: '2026-09-01T12:00:00.000Z', content: 'context', userDisplayName: null, userName: null })
  assert.deepEqual(event.mentions, [
    { kind: 'user', nativeId: 'bot' }, { kind: 'here', nativeId: null },
  ])
  assert.equal(event.attachments[0].kind, 'image')
  assert.equal(attachmentMessageContent(`[file:${fileId}:image.png]`,
    inboundAttachments({ content: '', attachments: [{ fileId, name: 'image.png' }] })),
  '[User sent attachment(s) without accompanying text.]')
  const repeatedMentions = Array.from({ length: 10_000 }, (_, index) => `user-${index % 150}`)
  assert.deepEqual(inboundMentions({ userIds: repeatedMentions, everyone: true, here: true }),
    Array.from({ length: 100 }, (_, index) => ({ kind: 'user', nativeId: `user-${index}` })))
})

test('attachment commands and topology events fail closed on malformed identity', () => {
  const operationId = '123e4567-e89b-42d3-a456-426614174000'
  assert.equal(validateAttachmentCommand({ operationId,
    nativeId: 'file', scopeId: null }).nativeId, 'file')
  assert.throws(() => validateAttachmentCommand({ operationId,
    nativeId: '', scopeId: null }), /attachment command/)
  assert.throws(() => validateAttachmentCommand({ operationId: '../escape',
    nativeId: 'file', scopeId: null }), /attachment command/)
  assert.throws(() => inboundAttachments({ content: '', attachments: [
    { fileId: '', name: 'broken.txt' },
  ] }), /invalid attachment metadata/)
  assert.throws(() => inboundAttachments({ content: '', attachments: [
    { fileId: 'same-file', name: 'first.txt' },
    { fileId: 'same-file', name: 'second.txt' },
  ] }), /duplicate attachment metadata/)
  const excessiveAttachments = Array.from({ length: 10_000 }, (_, index) => ({
    fileId: `file-${index}`, name: `file-${index}.txt`,
  }))
  try {
    inboundAttachments({ content: '', attachments: excessiveAttachments })
    assert.fail('expected excessive attachments to be rejected')
  } catch (reason) {
    assert.equal(reason.dropReason, 'too_many_attachments')
  }
  const event = topologyEnvelope('conversation_unavailable', {
    serverId: 'server', channelId: 'channel',
  }, Date.parse('2026-09-01T12:00:00Z'))
  assert.equal(event.scopeId, 'server')
  assert.equal(event.conversationId, 'channel')
  assert.match(event.eventKey, /^topology:conversation_unavailable:/)
  const nextEvent = topologyEnvelope('conversation_available', {
    serverId: 'server', channelId: 'channel',
  }, Date.parse('2026-09-01T12:00:00Z'))
  assert.ok(Date.parse(nextEvent.occurredAt) > Date.parse(event.occurredAt))
  assert.throws(() => topologyEnvelope('subconversation_changed', {
    serverId: 'server', parentChannelId: 'channel',
  }), /topology event identity/)
})

// The registry built-ins the server sends at startup (CommandRegistry.NativeChannelCommands;
// CommandRegistryTests pins the same list on the server side).
const NATIVE_COMMANDS = [
  { name: 'new', description: 'Start a fresh Harness conversation', kind: 'control', option: null },
  { name: 'stop', description: 'Stop the active Harness response', kind: 'control',
    option: { name: 'scope', description: 'all also stops the subagents still working' } },
  { name: 'cancel', description: 'Cancel the active Harness response', kind: 'control',
    option: { name: 'scope', description: 'all also stops the subagents still working' } },
  { name: 'model', description: 'Show or select the Harness model', kind: 'control',
    option: { name: 'model', description: 'Exact provider model ID; omit to show models' } },
  { name: 'think', description: 'Show or select the thinking level', kind: 'control',
    option: { name: 'level', description: 'Exact thinking level; use default to reset' } },
  { name: 'status', description: 'Show the current Harness conversation status', kind: 'control', option: null },
  { name: 'help', description: 'Show available Harness commands', kind: 'control', option: null },
  { name: 'compact', description: 'Summarize older conversation history now', kind: 'control', option: null },
  { name: 'init', description: 'Create or improve AGENTS.md for this workspace', kind: 'turn',
    option: { name: 'focus', description: 'Optional focus or constraints for AGENTS.md' } },
]

test('channel controls translate Cloak syntax into generic registry commands', () => {
  const commands = nativeCommandTable(NATIVE_COMMANDS)
  assert.deepEqual(parseDirectControl('/new', commands), { name: 'new', argument: null })
  assert.deepEqual(parseDirectControl('/STOP', commands), { name: 'stop', argument: null })
  assert.deepEqual(parseDirectControl('/stop all', commands), { name: 'stop', argument: 'all' })
  assert.deepEqual(parseDirectControl('/cancel', commands), { name: 'cancel', argument: null })
  assert.deepEqual(parseDirectControl('/model provider/model name', commands),
    { name: 'model', argument: 'provider/model name' })
  assert.deepEqual(parseDirectControl('/think high', commands), { name: 'think', argument: 'high' })
  assert.deepEqual(parseDirectControl('/status', commands), { name: 'status', argument: null })
  assert.deepEqual(parseDirectControl('/help', commands), { name: 'help', argument: null })
  assert.deepEqual(parseDirectControl('/compact', commands), { name: 'compact', argument: null })
  assert.equal(parseDirectControl('/new extra', commands), null)
  assert.deepEqual(parseRecoveredServerControl('/status', commands), {
    name: 'status', argument: null,
  })
  assert.deepEqual(parseRecoveredServerControl('/new extra', commands), {
    name: 'help', argument: null,
  })
  assert.equal(parseRecoveredServerControl('ordinary message', commands), null)
  assert.equal(parseDirectControl('/unknown', commands), null)
  assert.equal(parseDirectControl(`/model ${'x'.repeat(501)}`, commands), null)
  assert.equal(isRegisteredControlText('/new extra', commands), true)
  assert.equal(isRegisteredControlText('/model', commands), true)
  assert.equal(isRegisteredControlText('/model-name', commands), false)
  assert.equal(isRegisteredControlText('/unknown', commands), false)
  // Turn commands and templates are message text resolved by the server.
  assert.equal(parseDirectControl('/init focus on tests', commands), null)
  assert.equal(isRegisteredControlText('/init', commands), false)
  assert.equal(parseRecoveredServerControl('/init', commands), null)
  assert.equal(parseDirectControl('/review 42', commands), null)
  assert.equal(commandMessageText('init'), '/init')
  assert.equal(commandMessageText('init', 'focus on tests'), '/init focus on tests')
  // Without a server registration a name is ordinary text.
  assert.equal(parseDirectControl('/new', nativeCommandTable([])), null)

  const msg = { content: '/model next', authorId: 'user', authorName: 'User',
    messageId: 'command', serverId: null, channelId: 'dm', isDM: true,
    createdAt: new Date('2026-01-02T03:04:05Z') }
  assert.deepEqual(controlEnvelope(msg, null, 'model', 'next'), {
    type: 'inbound', eventKey: 'message:command', kind: 'command', commandName: 'model',
    messageId: 'command',
    scopeId: null, conversationId: 'dm', threadId: null, conversationKind: 'direct',
    userId: 'user', userDisplayName: 'User', content: 'next',
    occurredAt: '2026-01-02T03:04:05.000Z', groupId: null,
    repliedTo: null, mentions: [], attachments: [],
  })
})

test('native registration keeps every current declaration and routes turn commands as text', () => {
  const registry = new CommandRegistry()
  const emitted = []
  registerNativeCommands(registry, nativeCommandTable(NATIVE_COMMANDS),
    (message, command, argument) => emitted.push([message, command.name, command.kind, argument]))
  // The pinned SDK validates each declaration; the pre-registry ones are unchanged.
  const declarations = Object.fromEntries(registry.list().map((declaration) => [declaration.name, declaration]))
  assert.deepEqual(declarations.new, { name: 'new', description: 'Start a fresh Harness conversation' })
  const stopOptions = [{ name: 'scope', description: 'all also stops the subagents still working', type: 'string', required: false }]
  assert.deepEqual(declarations.stop, { name: 'stop', description: 'Stop the active Harness response', options: stopOptions })
  assert.deepEqual(declarations.cancel, { name: 'cancel', description: 'Cancel the active Harness response', options: stopOptions })
  assert.deepEqual(declarations.model, { name: 'model', description: 'Show or select the Harness model',
    options: [{ name: 'model', description: 'Exact provider model ID; omit to show models',
      type: 'string', required: false }] })
  assert.deepEqual(declarations.think, { name: 'think', description: 'Show or select the thinking level',
    options: [{ name: 'level', description: 'Exact thinking level; use default to reset',
      type: 'string', required: false }] })
  assert.deepEqual(declarations.status, { name: 'status', description: 'Show the current Harness conversation status' })
  assert.deepEqual(declarations.help, { name: 'help', description: 'Show available Harness commands' })
  assert.equal(registry.size, NATIVE_COMMANDS.length)

  const context = (name, args) => ({ message: { messageId: name }, getString: (key) => args[key] ?? null })
  registry.get('model').handler(context('model', { model: 'next' }))
  registry.get('stop').handler(context('stop', {}))
  registry.get('init').handler(context('init', { focus: 'tests first' }))
  assert.deepEqual(emitted.map(([, name, kind, argument]) => [name, kind, argument]), [
    ['model', 'control', 'next'], ['stop', 'control', null], ['init', 'turn', 'tests first'],
  ])

  const msg = { content: '', authorId: 'user', authorName: 'User', messageId: 'native',
    serverId: 'server', channelId: 'channel', isDM: false, createdAt: new Date('2026-01-02T03:04:05Z') }
  const commands = nativeCommandTable(NATIVE_COMMANDS)
  const turn = commandEnvelope(msg, null, commands.get('init'), 'tests first')
  assert.equal(turn.kind, 'message')
  assert.equal(turn.content, '/init tests first')
  assert.equal(turn.eventKey, 'message:native')
  assert.equal(commandEnvelope({ ...msg, content: '/init' }, null, commands.get('init')).content, '/init')
  const control = commandEnvelope({ ...msg, content: '/status' }, null, commands.get('status'))
  assert.equal(control.kind, 'command')
  assert.equal(control.commandName, 'status')
  assert.equal(control.content, null)
})

test('startup accepts only bounded, well-formed native command registrations', () => {
  const base = { mode: 'runtime', token: 'a.b.secret',
    keystorePath: '/state/keys.json', mediaRoot: '/tmp/media', outboundAttachmentLimits: OUTBOUND_ATTACHMENT_LIMITS,
    inboundAttachmentMaxBytes: INBOUND_ATTACHMENT_MAX_BYTES }
  const config = parseStartup({ ...base, commands: NATIVE_COMMANDS })
  assert.deepEqual([...config.commands.keys()],
    ['new', 'stop', 'cancel', 'model', 'think', 'status', 'help', 'compact', 'init'])
  assert.deepEqual(config.commands.get('model').option,
    { name: 'model', description: 'Exact provider model ID; omit to show models' })
  assert.equal(config.commands.get('init').kind, 'turn')
  for (const invalid of [
    undefined,
    'new',
    [{ name: 'New', description: 'x', kind: 'control', option: null }],
    [{ name: '-new', description: 'x', kind: 'control', option: null }],
    [{ name: 'new', description: '', kind: 'control', option: null }],
    [{ name: 'new', description: 'x'.repeat(101), kind: 'control', option: null }],
    [{ name: 'new', description: 'x', kind: 'other', option: null }],
    [{ name: 'new', description: 'x', kind: 'control', option: { name: 'Bad', description: 'x' } }],
    [{ name: 'new', description: 'x', kind: 'control', option: null },
      { name: 'new', description: 'y', kind: 'control', option: null }],
    Array.from({ length: 41 }, (_, index) => ({ name: `c${index}`, description: 'x', kind: 'control', option: null })),
  ])
    assert.throws(() => parseStartup({ ...base, commands: invalid }), /Invalid Cloak bridge startup/)
})

test('large outbound text is split on unicode boundaries within the byte ceiling', () => {
  const chunks = splitForSend(`ab😀cd😀ef`, 6)
  assert.deepEqual(chunks, ['ab😀', 'cd😀', 'ef'])
  assert.ok(chunks.every((chunk) => Buffer.byteLength(chunk, 'utf8') <= 6))
  assert.deepEqual(splitForSend('abc', 1), ['a', 'b', 'c'])
  assert.throws(() => splitForSend('😀', 3), /cannot contain one Unicode character/)
})

test('outbound splitting matches the greedy per-code-point split for every byte width', () => {
  // Independent oracle: one code point at a time, its UTF-8 length from Buffer.
  const oracle = (content, maximumBytes) => {
    const chunks = []
    let current = ''
    let currentBytes = 0
    for (const character of content) {
      const bytes = Buffer.byteLength(character, 'utf8')
      if (bytes > maximumBytes) throw new Error('cannot contain one Unicode character')
      if (currentBytes > 0 && currentBytes + bytes > maximumBytes) { chunks.push(current); current = ''; currentBytes = 0 }
      current += character; currentBytes += bytes
    }
    if (current) chunks.push(current)
    return chunks
  }
  // One-, two-, three- and four-byte code points, including each width's first and last.
  const alphabet = ['a', '\u007f', '\u0080', 'é', '߿', 'ࠀ', '世', '퟿', '', '￿', '😀', '\u{10000}', '\u{10ffff}']
  let state = 9
  const next = (limit) => { state = (Math.imul(state, 1_103_515_245) + 12_345) >>> 0; return state % limit }
  for (let round = 0; round < 400; round++) {
    const content = Array.from({ length: 1 + next(60) }, () => alphabet[next(alphabet.length)]).join('')
    for (const maximumBytes of [1, 2, 3, 4, 5, 7, 8, 13, 64, 1_000]) {
      let expected
      try { expected = oracle(content, maximumBytes) } catch { expected = null }
      if (expected === null) assert.throws(() => splitForSend(content, maximumBytes), /cannot contain one Unicode character/)
      else assert.deepEqual(splitForSend(content, maximumBytes), expected, JSON.stringify([content, maximumBytes]))
    }
  }
  const largest = 'x'.repeat(524_287) + '😀' + 'y'.repeat(600_000)
  assert.deepEqual(splitForSend(largest), oracle(largest, 524_288))
})

function receiptFixture(overrides = {}) {
  return { messageId: 'persisted', authorId: 'bot', createdAt: new Date('2026-09-06T00:00:00Z'),
    isDM: false, serverId: 'server', channelId: 'channel', ...overrides }
}

function sendFixture(overrides = {}) {
  return { deliveryId: 'delivery', content: 'hello', conversationKind: 'group',
    conversationId: 'channel', scopeId: 'server', targetUserId: null,
    threadId: null, groupId: null, replyTo: null, mentions: [], ...overrides }
}

test('SDK receipts confirm persisted sends and uncertain receipts never become retries', async () => {
  // sendAck advertises the new wire-4 acceptance frame, not legacy own-echo
  // receipts. A wire-3 server can still settle ack:true through its firehose.
  const client = { user: { id: 'bot' }, capabilities: () => ({ wire: 3, sendAck: false }),
    async send(server, channel, text, options) {
    assert.deepEqual([server, channel, text], ['server', 'channel', 'hello'])
    assert.equal(options.ack, true)
    assert.equal(options.ackTimeoutMs, 15_000)
    return receiptFixture()
  } }
  assert.deepEqual(await executeSend(sendFixture(), client), {
    outcome: 'sent', externalMessageId: 'persisted',
  })
  for (const change of [{ authorId: 'other' }, { channelId: 'elsewhere' },
    { serverId: 'elsewhere' }, { createdAt: null }, { messageId: '' }, { isDM: true }])
    assert.throws(() => validateSendReceipt(receiptFixture(change), sendFixture(), client),
      CloakSendTimeoutError)
  const timeout = new CloakSendTimeoutError('No receipt', { serverId: 'server', channelId: 'channel' })
  assert.equal(classifySendError(timeout).outcome, 'indeterminate')
  assert.equal((await executeSend(sendFixture(), {
    user: client.user, async send() { throw timeout },
  })).outcome, 'indeterminate')
  assert.equal((await executeSend(sendFixture(), {
    user: client.user, async send() { throw new CloakActionError(1, -4, 'Denied') },
  })).outcome, 'rejected')
})

test('multi-file delivery uploads one message with one receipt and no plaintext file bytes in result', async () => {
  const attachments = ['one', 'two'].map((name) => ({ path: `/private/${name}`,
    fileName: `${name}.txt`, kind: 'file', byteLength: 3, mediaType: 'text/plain' }))
  let calls = 0
  const result = await executeSend(sendFixture({ attachments }), {
    user: { id: 'bot' }, async sendFiles(server, channel, files, options) {
      calls++
      assert.equal(files.length, 2)
      assert.equal(options.text, 'hello')
      assert.equal(options.ack, true)
      assert.ok(options.signal instanceof AbortSignal)
      return receiptFixture()
    },
  }, async (attachment) => ({ name: attachment.fileName, bytes: Buffer.from('abc') }))
  assert.equal(calls, 1)
  assert.deepEqual(result, { outcome: 'sent', externalMessageId: 'persisted' })
})

test('a generated clip leads its reply as its own message, before the text and the other files', async () => {
  const clip = { path: '/private/clip', fileName: 'music.ogg', kind: 'audio', byteLength: 3,
    mediaType: 'audio/ogg', leading: true }
  const notes = { path: '/private/notes', fileName: 'notes.txt', kind: 'file', byteLength: 3,
    mediaType: 'text/plain', leading: false }
  const replyTo = { messageId: 'source', userId: 'peer', occurredAt: '2026-10-28T00:00:00.000Z' }
  const read = async (attachment) => ({ name: attachment.fileName, bytes: Buffer.from('abc') })
  const calls = []
  const client = { user: { id: 'bot' },
    async sendFiles(server, channel, files, options) {
      calls.push({ files: files.map((file) => file.name), text: options.text, replyTo: options.replyTo?.messageId ?? null })
      return receiptFixture()
    },
    async send(server, channel, text, options) {
      calls.push({ text, replyTo: options?.replyTo?.messageId ?? null }); return receiptFixture()
    } }
  assert.deepEqual(await executeSend(sendFixture({ attachments: [notes, clip], replyTo }), client, read),
    { outcome: 'sent', externalMessageId: 'persisted' })
  // The clip first, alone and without the reply reference; then the text, which keeps it, with the other files.
  assert.deepEqual(calls, [
    { files: ['music.ogg'], text: undefined, replyTo: null },
    { files: ['notes.txt'], text: 'hello', replyTo: 'source' }])

  calls.length = 0
  assert.deepEqual(await executeSend(sendFixture({ attachments: [clip], replyTo }), client, read),
    { outcome: 'sent', externalMessageId: 'persisted' })
  assert.deepEqual(calls, [{ files: ['music.ogg'], text: undefined, replyTo: null }, { text: 'hello', replyTo: 'source' }])

  // A direct message the same way.
  const dm = []
  await executeSend(sendFixture({ conversationKind: 'direct', scopeId: null, targetUserId: 'peer', attachments: [clip] }), {
    user: { id: 'bot' },
    async sendFilesDM(user, files, options) { dm.push(['files', files.map((file) => file.name), options.text]); return receiptFixture({ isDM: true, serverId: null }) },
    async sendDM(user, text) { dm.push(['text', text]); return receiptFixture({ isDM: true, serverId: null }) },
  }, read)
  assert.deepEqual(dm, [['files', ['music.ogg'], undefined], ['text', 'hello']])

  // A clip read from its spool before anything is sent: a local failure leaves the reply definitely unsent.
  assert.equal((await executeSend(sendFixture({ attachments: [clip, notes] }), {
    user: { id: 'bot' }, async sendFiles() { assert.fail('Nothing is sent before every file is read') },
  }, async (attachment) => { if (attachment.leading !== true) throw new Error('Spool missing'); return read(attachment) })).outcome, 'failed')
  assert.throws(() => validateSendCommand(sendFixture({ attachments: [{ ...clip, leading: 'yes' }] })), /Invalid Cloak send/)
})

test('startup requires bounded outbound attachment limits and installs exactly Core values', () => {
  const base = { mode: 'runtime', token: 'a.b.secret', keystorePath: '/state/keys.json',
    mediaRoot: '/tmp/media', commands: [] }
  assert.deepEqual(parseStartup({ ...base, outboundAttachmentLimits: OUTBOUND_ATTACHMENT_LIMITS,
    inboundAttachmentMaxBytes: INBOUND_ATTACHMENT_MAX_BYTES })
    .outboundAttachmentLimits, OUTBOUND_ATTACHMENT_LIMITS)
  assert.equal(parseStartup({ ...base, outboundAttachmentLimits: OUTBOUND_ATTACHMENT_LIMITS,
    inboundAttachmentMaxBytes: INBOUND_ATTACHMENT_MAX_BYTES }).inboundAttachmentMaxBytes, INBOUND_ATTACHMENT_MAX_BYTES)
  for (const inbound of [undefined, 0, 1.5, 257 * 1024 * 1024, '26214400'])
    assert.throws(() => parseStartup({ ...base, outboundAttachmentLimits: OUTBOUND_ATTACHMENT_LIMITS,
      inboundAttachmentMaxBytes: inbound }), /Invalid Cloak bridge startup/)
  for (const limits of [undefined, null, {}, { ...OUTBOUND_ATTACHMENT_LIMITS, maxFiles: 0 },
    { ...OUTBOUND_ATTACHMENT_LIMITS, maxFiles: 33 }, { ...OUTBOUND_ATTACHMENT_LIMITS, maxFileBytes: 0 },
    { ...OUTBOUND_ATTACHMENT_LIMITS, maxFileBytes: 1.5 },
    { ...OUTBOUND_ATTACHMENT_LIMITS, maxTotalBytes: 1024 },
    { ...OUTBOUND_ATTACHMENT_LIMITS, maxTotalBytes: 257 * 1024 * 1024 }])
    assert.throws(() => parseStartup({ ...base, outboundAttachmentLimits: limits,
      inboundAttachmentMaxBytes: INBOUND_ATTACHMENT_MAX_BYTES }), /Invalid Cloak bridge startup/)
  const file = (byteLength) => ({ path: '/private/file', fileName: 'f.bin', kind: 'file',
    mediaType: null, byteLength })
  const command = (attachments, skippedAttachments) => sendFixture({ attachments, skippedAttachments })
  assert.equal(validateSendCommand(command([file(10 * 1024 * 1024)])).attachments.length, 1)
  assert.throws(() => validateSendCommand(command([file(10 * 1024 * 1024 + 1)])), /Invalid Cloak send/)
  assert.throws(() => validateSendCommand(command(Array.from({ length: 3 }, () => file(9 * 1024 * 1024)))),
    /Invalid Cloak send/)
  assert.throws(() => validateSendCommand(command(Array.from({ length: 9 }, () => file(1)))),
    /Invalid Cloak send/)
  assert.equal(validateSendCommand(command([], [{ fileName: 'big.mp4', byteLength: 1, reason: 'file_size' }]))
    .skippedAttachments.length, 1)
  for (const skipped of [[{ fileName: '', byteLength: 1, reason: 'file_size' }],
    [{ fileName: 'a', byteLength: -1, reason: 'file_size' }],
    [{ fileName: 'a', byteLength: 1, reason: 'rejected' }], [null], {}])
    assert.throws(() => validateSendCommand(command([], skipped)), /Invalid Cloak send/)
})

test('a delivery over the Cloak limits sends its text and the files that fit, naming every skipped file', async () => {
  const skippedAttachments = [
    { fileName: 'clip.mp4', byteLength: 12 * 1024 * 1024, reason: 'file_size' },
    { fileName: 'second.bin', byteLength: 9 * 1024 * 1024, reason: 'total_size' },
    { fileName: 'ninth.txt', byteLength: 3, reason: 'file_count' }]
  const attachments = [{ path: '/private/one', fileName: 'one.txt', kind: 'file', byteLength: 3,
    mediaType: 'text/plain' }]
  let caption = null
  const result = await executeSend(sendFixture({ attachments, skippedAttachments }), {
    user: { id: 'bot' }, async sendFiles(server, channel, files, options) {
      assert.deepEqual(files.map((item) => item.name), ['one.txt'])
      caption = options.text
      return receiptFixture()
    },
  }, async (attachment) => ({ name: attachment.fileName, bytes: Buffer.from('abc') }))
  assert.deepEqual(result, { outcome: 'sent', externalMessageId: 'persisted', skippedAttachments: 3 })
  assert.equal(caption, 'hello\n\n[3 files were not attached:\n'
    + "- clip.mp4 (12 MiB): larger than Cloak's 10 MiB per-file limit\n"
    + "- second.bin (9 MiB): would pass Cloak's 25 MiB per-message limit\n"
    + "- ninth.txt (3 B): over Cloak's 8-file per-message limit]")

  // Nothing fits: plain text still goes out (never as a card, which could not show the note).
  const presentation = {
    kind: 'turn_result', title: 'Harness response', summary: 'Answer', tone: 'success',
    footer: null, metrics: [], question: null,
    sections: [{ kind: 'answer', heading: 'Response', content: 'Answer',
      collapsible: false, initiallyExpanded: true, truncated: false }] }
  const only = sendFixture({ attachments: [], skippedAttachments: skippedAttachments.slice(0, 1), presentation })
  assert.equal(cloakCardProjection(only), null)
  const sent = []
  assert.deepEqual(await executeSend(only, { user: { id: 'bot' },
    async sendCard() { assert.fail('A skipped-file note never rides a card') },
    async sendFiles() { assert.fail('No upload without an included file') },
    async send(server, channel, text) { sent.push(text); return receiptFixture() },
  }), { outcome: 'sent', externalMessageId: 'persisted', skippedAttachments: 1 })
  assert.deepEqual(sent, ["hello\n\n[1 file was not attached:\n- clip.mp4 (12 MiB): larger than Cloak's 10 MiB per-file limit]"])
  assert.equal(withSkippedAttachmentNote('hello', []), 'hello')
})

test('an upload the owner tier refuses as too large still delivers the text and names the files', async () => {
  const attachments = ['one', 'two'].map((name) => ({ path: `/private/${name}`,
    fileName: `${name}.png`, kind: 'image', byteLength: 2 * 1024 * 1024, mediaType: 'image/png' }))
  const sent = []
  const result = await executeSend(sendFixture({ attachments, replyTo: {
    messageId: 'source', userId: 'peer', occurredAt: '2026-10-28T00:00:00.000Z' } }), {
    user: { id: 'bot' },
    async sendFiles() {
      throw new CloakRestError(413, '/api/files/upload', 'File too large', 'file_too_large', '{}')
    },
    async send(server, channel, text, options) {
      sent.push({ text, replyTo: options?.replyTo?.messageId ?? null }); return receiptFixture()
    },
  }, async (attachment) => ({ name: attachment.fileName, bytes: Buffer.alloc(1) }))
  assert.deepEqual(result, { outcome: 'sent', externalMessageId: 'persisted', skippedAttachments: 2 })
  assert.deepEqual(sent, [{ replyTo: 'source', text: 'hello\n\n[2 files were not attached:\n'
    + '- one.png (2 MiB): Cloak refused the upload (file_too_large)\n'
    + '- two.png (2 MiB): Cloak refused the upload (file_too_large)]' }])
  // Any other upload failure keeps its classification; nothing is resent as text.
  let texts = 0
  assert.equal((await executeSend(sendFixture({ attachments }), { user: { id: 'bot' },
    async sendFiles() { throw new CloakRestError(500, '/api/files/upload', 'Server error') },
    async send() { texts++; return receiptFixture() },
  }, async (attachment) => ({ name: attachment.fileName, bytes: Buffer.alloc(1) }))).outcome, 'indeterminate')
  assert.equal(texts, 0)
})

test('partial multipart acknowledgements are indeterminate without automatic resend', async () => {
  let calls = 0
  const result = await executeSend(sendFixture({ content: 'x'.repeat(524_289) }), {
    user: { id: 'bot' }, async send() {
      if (++calls === 1) return receiptFixture()
      throw new CloakActionError(1, -4, 'Denied')
    },
  })
  assert.equal(calls, 2)
  assert.equal(result.outcome, 'indeterminate')
  assert.match(result.error, /partial/)
})

test('raw SDK send errors remain uncertain while local spool failures are definitely unsent', async () => {
  assert.equal((await executeSend(sendFixture(), { user: { id: 'bot' },
    async send() { throw new Error('Socket write failed') },
  })).outcome, 'indeterminate')
  const attachment = { path: '/private/missing', fileName: 'missing.txt', kind: 'file', byteLength: 1 }
  assert.equal((await executeSend(sendFixture({ attachments: [attachment] }), {
    user: { id: 'bot' }, async sendFiles() { assert.fail('No SDK call before local read succeeds') },
  }, async () => { throw new Error('Spool missing') })).outcome, 'failed')
})

test('attachment downloads pass the supported 90-second signal and preserve timeout failures', async (context) => {
  const controller = new AbortController()
  let deadlines = 0
  context.mock.method(AbortSignal, 'timeout', (milliseconds) => {
    deadlines++; assert.equal(milliseconds, 90_000); return controller.signal
  })
  const command = { operationId: '2e3891fa-54e1-468e-88be-16614c51f847',
    nativeId: 'file', scopeId: 'server' }
  const client = { user: { id: 'bot' }, async downloadAttachment(file, server, options) {
    assert.deepEqual([file, server], ['file', 'server'])
    assert.equal(options.signal, controller.signal)
    return { bytes: Buffer.from('file contents') }
  } }
  assert.deepEqual(await downloadAttachmentBytes(command, client), Buffer.from('file contents'))
  const expired = new DOMException('Download timed out', 'TimeoutError')
  controller.abort(expired)
  await assert.rejects(downloadAttachmentBytes(command, { ...client,
    async downloadAttachment(file, server, options) { options.signal.throwIfAborted() },
  }), (error) => error === expired)
  assert.equal(deadlines, 2)
  // Core's 25 MiB limit is the one bound: a file at it downloads, one past it is reported too
  // large with its size so Core can name it in the turn.
  assert.equal((await downloadAttachmentBytes(command, { ...client,
    downloadAttachment: async () => ({ bytes: Buffer.alloc(INBOUND_ATTACHMENT_MAX_BYTES) }),
  })).length, INBOUND_ATTACHMENT_MAX_BYTES)
  await assert.rejects(downloadAttachmentBytes(command, { ...client,
    downloadAttachment: async () => ({ bytes: Buffer.alloc(INBOUND_ATTACHMENT_MAX_BYTES + 1) }),
  }), (error) => error.permanent === true && error.tooLarge === true
    && error.observedByteLength === INBOUND_ATTACHMENT_MAX_BYTES + 1)
  const tooLarge = await downloadAttachmentBytes(command, { ...client,
    downloadAttachment: async () => ({ bytes: Buffer.alloc(INBOUND_ATTACHMENT_MAX_BYTES + 1) }) }).catch((error) => error)
  assert.deepEqual(attachmentFailureEnvelope(command.operationId, tooLarge), { type: 'attachment_result',
    operationId: command.operationId, succeeded: false, retryable: false,
    error: 'Cloak attachment exceeds the Harness size limit.', tooLarge: true,
    observedByteLength: INBOUND_ATTACHMENT_MAX_BYTES + 1 })
  assert.equal('tooLarge' in attachmentFailureEnvelope(command.operationId, expired), false)
})

// SDK 0.7.1 leaves about three times a downloaded file as garbage, which an idle bridge would keep after Core's media
// lease ends. The bridge collects it after the spool is written, and after a failed download, before it reports.
test('an attachment download collects its garbage before it reports its outcome', async () => {
  const root = await mkdtemp(join(tmpdir(), 'cloak-download-'))
  try {
    const command = { operationId: '2e3891fa-54e1-468e-88be-16614c51f847', nativeId: 'file', scopeId: 'server' }
    const spool = join(root, `${command.operationId}.attachment`)
    const collected = []
    const collect = () => collected.push(existsSync(spool) ? readFileSync(spool, 'utf8') : null)
    let result = downloadAttachmentToSpool(command, { user: { id: 'bot' },
      downloadAttachment: async () => ({ bytes: Buffer.from('file contents') }) }, root, collect)
    assert.deepEqual(collected, [])
    assert.deepEqual(await result, { type: 'attachment_result', operationId: command.operationId,
      succeeded: true, retryable: false, byteLength: 13 })
    assert.deepEqual(collected, ['file contents'])
    await rm(spool)
    result = await downloadAttachmentToSpool(command, { user: { id: 'bot' },
      downloadAttachment: async () => ({ bytes: Buffer.alloc(INBOUND_ATTACHMENT_MAX_BYTES + 1) }) }, root, collect)
    assert.equal(result.tooLarge, true)
    assert.deepEqual(collected, ['file contents', null])
  } finally { await rm(root, { recursive: true, force: true }) }
})

test('DM and forum sends validate persisted native routes', async () => {
  const dm = sendFixture({ conversationKind: 'direct', conversationId: 'dm', scopeId: null,
    targetUserId: 'peer' })
  assert.equal((await executeSend(dm, { user: { id: 'bot' },
    async sendDM(peer, text, options) {
      assert.equal(peer, 'peer'); assert.equal(options.ack, true)
      return receiptFixture({ isDM: true, serverId: null, channelId: 'dm' })
    },
  })).outcome, 'sent')
  assert.equal((await executeSend(sendFixture({ threadId: 'post' }), {
    user: { id: 'bot' }, postParent: () => 'channel',
    async send(server, channel, text, options) {
      assert.equal(options.postId, 'post'); assert.equal(options.threadId, undefined)
      return receiptFixture({ channelId: 'post' })
    },
  })).outcome, 'sent')
})

test('typing targets direct peers and the actual thread or forum post', async () => {
  const base = { indicatorId: 'typing', scopeId: 'server', conversationId: 'channel', isTyping: true }
  const calls = []
  const client = { postParent: () => 'channel',
    async sendTyping(...args) { calls.push(args) }, async sendTypingDM(...args) { calls.push(args) } }
  await executeTyping({ ...base, threadId: 'post' }, client)
  assert.deepEqual(calls.pop(), ['server', 'channel', true, { postId: 'post' }])
  await executeTyping({ ...base, conversationKind: 'direct', scopeId: null,
    conversationId: 'dm', targetUserId: 'peer' }, client)
  assert.deepEqual(calls.pop(), ['peer', true])
  await assert.rejects(executeTyping({ ...base, conversationKind: 'direct',
    targetUserId: 'peer' }, client), /Invalid Cloak typing/)
})

test('point container lookup avoids scans and rejects cross-parent results', async () => {
  const command = sendFixture({ threadId: 'child' })
  let calls = 0
  const client = { capabilities: () => ({ resolveContainer: true }),
    async resolveContainer(server, child) {
      calls++; assert.deepEqual([server, child], ['server', 'child'])
      return { kind: 'post', parentChannelId: 'channel' }
    } }
  assert.equal(await resolveSubconversationKind(command, client), 'post')
  assert.equal(calls, 1)
  await assert.rejects(resolveSubconversationKind(command, { ...client,
    resolveContainer: async () => ({ kind: 'post', parentChannelId: 'other' }),
  }), /configured parent/)
  // Knowing that a configured parent is a forum does not prove the child is
  // one of its posts. Prefer the advertised point lookup on a cold child.
  await assert.rejects(resolveSubconversationKind(command, { ...client,
    resolveContainer: async () => ({ kind: 'post', parentChannelId: 'other' }),
  }, new Set([JSON.stringify(['server', 'channel'])])), /configured parent/)
  assert.equal(await resolveSubconversationKind(command, {},
    new Set([JSON.stringify(['server', 'channel'])])), 'post')
})

async function invalidBridgeInput(payload, keepStdinOpen = false) {
  const child = spawn(process.execPath, ['bridge.mjs'], { cwd: import.meta.dirname,
    stdio: ['pipe', 'pipe', 'pipe'] })
  // 'close', unlike 'exit', joins every owned stdio stream. Capture failures
  // without throwing from data callbacks and skipping physical child cleanup.
  const closed = new Promise(resolve => child.once('close', (code, signal) => resolve([code, signal])))
  let stdout = '', stderr = '', failure = null, expired = false
  child.once('error', reason => { failure ??= reason })
  child.stdin.on('error', reason => { failure ??= reason })
  for (const [stream, output] of [[child.stdout, true], [child.stderr, false]]) {
    stream.setEncoding('utf8')
    stream.on('error', reason => { failure ??= reason })
    stream.on('data', chunk => {
      if ((output ? stdout.length : stderr.length) + chunk.length > 16_384) {
        failure ??= new Error('Owned invalid-input fixture exceeded its output budget')
        child.kill('SIGKILL')
      } else if (output) stdout += chunk
      else stderr += chunk
    })
  }
  const timeout = setTimeout(() => { expired = true; child.kill('SIGKILL') }, 2_000)
  try {
    if (keepStdinOpen) child.stdin.write(payload)
    else child.stdin.end(payload)
    const [code, signal] = await closed
    if (failure) throw failure
    assert.equal(expired, false, 'Invalid input must settle before the fixture watchdog fires')
    assert.equal(signal, null)
    return { code, stdout, stderr }
  } finally {
    clearTimeout(timeout)
    if (child.exitCode === null && child.signalCode === null) child.kill('SIGKILL')
    child.stdin.destroy()
    await closed
  }
}

// Core starts node with --expose-gc (CloakBridgeLauncher.BridgeArguments); without it a download's memory would
// outlive its media lease, so a valid startup is refused before the bridge connects anywhere.
test('a bridge started without exposed garbage collection refuses its startup', async () => {
  const startup = { mode: 'runtime', token: 'a.b.secret', keystorePath: '/state/keys.json', mediaRoot: '/tmp/media',
    commands: [], outboundAttachmentLimits: OUTBOUND_ATTACHMENT_LIMITS, inboundAttachmentMaxBytes: INBOUND_ATTACHMENT_MAX_BYTES }
  const { code, stdout } = await invalidBridgeInput(`${JSON.stringify(startup)}\n`, true)
  assert.equal(code, 1)
  assert.deepEqual(JSON.parse(stdout), { type: 'fatal', category: 'unavailable',
    error: 'The Cloak bridge must run with node --expose-gc to return attachment download memory.' })
})

test('a fatal startup closes even while the supervisor keeps its stdin pipe open', async () => {
  const { code, stdout } = await invalidBridgeInput('{"mode":"invalid"}\n', true)
  assert.equal(code, 1)
  assert.deepEqual(JSON.parse(stdout), {
    type: 'fatal', category: 'unavailable', error: 'Invalid Cloak bridge startup message.',
  })
})

test('a malformed early line prevents later commands in the same input write', async () => {
  const { code, stdout } = await invalidBridgeInput('not-json\n{"mode":"invalid"}\n')
  assert.equal(code, 1)
  const envelopes = stdout.trim().split('\n').map((line) => JSON.parse(line))
  assert.deepEqual(envelopes, [{
    type: 'fatal', error: 'Cloak bridge received malformed JSON.',
  }])
})

test('invalid UTF-8 input is fatal before JSON or later commands execute', async () => {
  const payloads = [
    Buffer.concat([Buffer.from([0xff, 0x0a]), Buffer.from('{"mode":"invalid"}\n')]),
    Buffer.from([0xff]),
  ]
  for (const payload of payloads) {
    const { code, stdout } = await invalidBridgeInput(payload)
    assert.equal(code, 1)
    assert.deepEqual(stdout.trim().split('\n').map((line) => JSON.parse(line)), [{
      type: 'fatal', error: 'Cloak bridge input was not valid UTF-8.',
    }])
  }
})

test('closed command queue joins admitted work and never dispatches a new request', async () => {
  const queue = createBoundedSerialQueue(2)
  let release
  let completed = false
  const accepted = queue.run(() => new Promise(resolve => { release = resolve }))
  await Promise.resolve()
  let dispatched = false
  const queued = queue.run(() => { dispatched = true })
  const queuedRejection = assert.rejects(queued, reason => reason.retryable === true && /closed before.*dispatched/.test(reason.message))
  queue.close()
  const settled = queue.settled().then(() => { completed = true })
  await assert.rejects(queue.run(() => { throw new Error('must not execute') }), /closed.*not dispatched/)
  assert.equal(completed, false)
  release('receipt')
  assert.equal(await accepted, 'receipt')
  await settled
  await queuedRejection
  assert.equal(dispatched, false)
  assert.equal(completed, true)
})

test('owned decoder interruption joins actual native child close, not merely its kill signal', async () => {
  let child
  const decoder = createOwnedFfmpegResource('owned-fixture.wav', {
    spawnChild(executable, args, options) {
      assert.equal(options.detached, false)
      assert.equal(args[args.indexOf('-i') + 1], 'owned-fixture.wav')
      child = spawn(process.execPath, ['--eval', 'process.stdout.write(Buffer.alloc(640));setInterval(()=>{},1000)'], options)
      return child
    },
  })
  const reader = decoder.resource.pcm[Symbol.asyncIterator]()
  const frame = await reader.next()
  assert.equal(frame.done, false)
  assert.equal(frame.value.byteLength, 640)
  let settled = false
  const join = decoder.settled().then(() => { settled = true })
  await Promise.resolve()
  assert.equal(settled, false)
  decoder.stop()
  await join
  await reader.return()
  assert.equal(settled, true)
  assert.equal(child.signalCode, 'SIGKILL')
  assert.equal(child.exitCode, null)
})

test('aggregate PCM budget fails the whole receive operation and releases every owner', async () => {
  const budget = new PcmBufferBudget(10_000)
  let returned = false
  async function* frames() {
    try {
      for (const identity of ['one', 'two']) yield { identity, frame: {
        data: new Int16Array(1600).fill(1234), sampleRate: 16_000, channels: 1, samplesPerChannel: 1600,
      } }
    } finally { returned = true }
  }
  await assert.rejects(consumeVoiceFrames(frames(), () => true,
    () => { throw new Error('No utterance was complete; no fake success.') }, { bufferBudget: budget }),
  error => error.resourceLimit === true && /receive stream failed/.test(error.message))
  assert.equal(returned, true)
  assert.equal(budget.retainedBytes, 0)
  assert.ok(budget.peakBytes <= 10_000)
})

test('PCM output ownership lasts until the awaited consumer settles, including failure', async () => {
  const budget = new PcmBufferBudget(100_000)
  let release, observed = false
  async function* frames() {
    yield { identity: 'one', frame: { data: new Int16Array(4000).fill(1234),
      sampleRate: 16_000, channels: 1, samplesPerChannel: 4000 } }
  }
  const work = consumeVoiceFrames(frames(), () => true, async (_, pcm) => {
    observed = true
    assert.equal(budget.retainedBytes, pcm.byteLength)
    await new Promise(resolve => { release = resolve })
    assert.equal(budget.retainedBytes, pcm.byteLength)
    throw new Error('Owned write failed')
  }, { bufferBudget: budget })
  while (!observed) await Promise.resolve()
  assert.equal(budget.retainedBytes, 8000)
  release()
  await assert.rejects(work, /Owned write failed/)
  assert.equal(budget.retainedBytes, 0)
})

test('default60s segmentation has an explicit64MiB aggregate raw-buffer ceiling across speakers', async () => {
  const budget = new PcmBufferBudget()
  const snapshots = []
  async function* frames() {
    for (let speaker = 0; speaker < 40; speaker++) {
      // 59s keeps each default segment incomplete, so this exercises concurrent retained state.
      const samples = 59 * 16_000
      yield { identity: `speaker-${speaker}`, frame: { data: new Int16Array(samples).fill(1000),
        sampleRate: 16_000, channels: 1, samplesPerChannel: samples } }
      snapshots.push({ speakers: speaker + 1, retained: budget.retainedBytes,
        peak: budget.peakBytes, memory: process.memoryUsage() })
    }
  }
  await assert.rejects(consumeVoiceFrames(frames(), () => true, () => {
    throw new Error('No complete utterance should be reported after exhaustion')
  }, { bufferBudget: budget }), error => error.resourceLimit === true)
  assert.equal(budget.retainedBytes, 0)
  assert.ok(budget.peakBytes <= MAX_AGGREGATE_PCM_BYTES)
  assert.ok(snapshots.length > 1 && snapshots.length < 40)
  console.log(JSON.stringify({ check: 'Cloak aggregate PCM candidate budget', units: 'bytes',
    maximum: MAX_AGGREGATE_PCM_BYTES, peakReserved: budget.peakBytes, snapshots,
    limitation: 'Isolated controlled segmentation; RSS includes runtime/GC/native dependencies and is not a production room-capacity guarantee.' }))
})

test('transport failures after dispatch are indeterminate, not replayable retry receipts', () => {
  for (const status of [0, 429, 500, 503]) {
    assert.equal(classifySendError({ status, message: 'transport failure' }, true).outcome, 'indeterminate')
    assert.equal(classifySendError({ status, message: 'transport failure' }, false).outcome, 'retryable')
  }
})

// Core retires a question card whose MCP request is no longer pending, by the same edit as a used card.
const questionCard = (overrides = {}) => {
  const edits = []
  const message = {
    messageId: 'card', authorId: 'bot', serverId: 'server', channelId: 'channel', isDM: false,
    createdAt: new Date('2026-10-27T10:00:00Z'), content: 'MCP server asks: Which?\n\n1. A\n2. B',
    card: { embeds: [{ title: 'Request', description: 'Which?', footer: { text: 'Declined if not answered by 10:10 UTC' } }],
      components: [{ type: 'row', components: [{ type: 'select', customId: 'harness:q:one:question-1' }] }] },
    async editCard(edit) { edits.push(['card', edit]) },
    async edit(content) { edits.push(['text', content]) },
    ...overrides,
  }
  return { message, edits }
}
const retireCommand = (overrides = {}) => ({
  type: 'question_retire', operationId: 'op-1', conversationKind: 'group', scopeId: 'server', conversationId: 'channel',
  threadId: null, groupId: null, targetUserId: null, messageId: 'card', sentAt: '2026-10-27T10:00:00.000Z',
  questionId: 'question-1', outcome: 'Request answered', ...overrides,
})

test('a used question card and a retired one share one edit; the retirement shows its outcome once', () => {
  const { message } = questionCard()
  assert.deepEqual(retiredQuestionCard(message), { content: message.content, embed: message.card.embeds[0], components: [] })
  const retired = retiredQuestionCard(message, 'Request cancelled: Harness restarted before an answer.')
  assert.deepEqual(retired.components, [])
  assert.equal(retired.embed.footer.text, 'Request cancelled: Harness restarted before an answer.')
  assert.equal(retired.embed.title, 'Request')
  assert.equal(retired.content, `${message.content}\n\nRequest cancelled: Harness restarted before an answer.`)
  // Re-retiring an edited card leaves its text as it is.
  const edited = { ...message, content: retired.content, card: { embeds: [retired.embed], components: [] } }
  assert.equal(retiredQuestionCard(edited, 'Request cancelled: Harness restarted before an answer.').content, retired.content)
  assert.equal(questionCardRetired(edited, 'Request cancelled: Harness restarted before an answer.'), true)
  assert.equal(questionCardRetired(edited, 'Request answered'), false)
  assert.equal(questionCardRetired(message, 'Request answered'), false, 'controls remain')
  assert.equal(retiredQuestionCard(message, 'x'.repeat(300)).embed.footer.text.length, 256)
})

test('question retirement commands are validated by conversation kind', () => {
  assert.equal(validQuestionRetireCommand(retireCommand()), true)
  assert.equal(validQuestionRetireCommand(retireCommand({ threadId: 'thread' })), true)
  assert.equal(validQuestionRetireCommand(retireCommand({ conversationKind: 'direct', scopeId: null, targetUserId: 'peer' })), true)
  for (const invalid of [{ conversationKind: 'voice' }, { scopeId: null }, { targetUserId: 'peer' }, { messageId: '' }, { questionId: '' },
    { outcome: '' }, { operationId: null }, { sentAt: 'soon' }])
    assert.equal(validQuestionRetireCommand(retireCommand(invalid)), false, JSON.stringify(invalid))
  assert.equal(validQuestionRetireCommand(retireCommand({ conversationKind: 'direct', scopeId: null })), false, 'a DM names its peer')
  assert.equal(validQuestionRetireCommand(retireCommand({ conversationKind: 'direct', scopeId: null, targetUserId: 'peer', threadId: 't' })), false)
})

test('a question card is retired from the cache or found again in history, idempotently and only its own', async () => {
  const cached = questionCard()
  const state = { cards: new Map([['card', cached.message]]), echoes: new Map() }
  const client = { user: { id: 'bot' }, capabilities: () => ({}), async fetchMessages() { assert.fail('the cached card is used') } }
  await retireQuestionCard(retireCommand(), client, state)
  assert.equal(cached.edits.length, 1)
  assert.deepEqual(cached.edits[0][1].components, [])
  assert.equal(cached.edits[0][1].embed.footer.text, 'Request answered')
  assert.equal(state.cards.has('card'), false)

  // After a restart: found in the conversation's history (around its send time); already retired means no edit.
  const fetched = questionCard()
  const history = { user: { id: 'bot' }, capabilities: () => ({}), async fetchMessages(server, channel, options) {
    assert.deepEqual([server, channel, options.around?.toISOString(), options.threadId], ['server', 'channel', '2026-10-27T10:00:00.000Z', 'thread'])
    return [{ ...fetched.message, messageId: 'other' }, fetched.message]
  } }
  await retireQuestionCard(retireCommand({ threadId: 'thread', outcome: 'Request expired' }), history, null, 'thread')
  assert.equal(fetched.edits.length, 1)
  const done = { ...fetched.message, card: { embeds: [{ ...fetched.message.card.embeds[0], footer: { text: 'Request expired' } }], components: [] } }
  const again = { ...history, async fetchMessages() { return [done] } }
  await retireQuestionCard(retireCommand({ threadId: 'thread', outcome: 'Request expired' }), again, null, 'thread')
  assert.equal(fetched.edits.length, 1, 'an already retired card is not edited again')

  // A numbered question sent as plain text gets the outcome as its last paragraph.
  const text = questionCard({ card: undefined })
  await retireQuestionCard(retireCommand(), { ...client, async fetchMessages() { return [text.message] } }, null)
  assert.deepEqual(text.edits, [['text', `${text.message.content}\n\nRequest answered`]])

  // DMs are read through their peer.
  const dm = questionCard({ serverId: null, isDM: true })
  await retireQuestionCard(retireCommand({ conversationKind: 'direct', scopeId: null, targetUserId: 'peer' }),
    { user: { id: 'bot' }, capabilities: () => ({}), async fetchDmMessages(peer) { assert.equal(peer, 'peer'); return [dm.message] } }, null)
  assert.equal(dm.edits.length, 1)

  // Gone, another author's message, or a card of another question: not retryable.
  for (const messages of [[], [{ ...questionCard().message, authorId: 'someone' }],
    [questionCard({ card: { embeds: [], components: [{ type: 'row', components: [{ customId: 'harness:q:one:question-2' }] }] } }).message]])
    await assert.rejects(retireQuestionCard(retireCommand(), { ...client, async fetchMessages() { return messages } }, null),
      (error) => error.retryable === false)
  await assert.rejects(retireQuestionCard(retireCommand(), { capabilities: () => ({}) }, null), /not ready/)
})

test('bot state commands show and clear Thinking through the SDK and report their outcome', async () => {
  const { handleBotState } = await import('./bridge.mjs')
  const writes = []
  const client = { user: { id: 'bot' }, async setBotState(scopeId, state, options) { writes.push([scopeId, state, options]) } }
  const events = []
  const original = process.stdout.write
  process.stdout.write = (chunk) => { events.push(...String(chunk).trim().split('\n').map(line => JSON.parse(line))); return true }
  try {
    await handleBotState({ operationId: 'a', scopeId: 'server', state: 'thinking', ttlSeconds: 45 }, client)
    await handleBotState({ operationId: 'b', scopeId: 'server', state: 'clear', ttlSeconds: 45 }, client)
    await handleBotState({ operationId: 'c', scopeId: 'server', state: 'busy', ttlSeconds: 45 }, client)
    await handleBotState({ operationId: 'd', scopeId: 'server', state: 'thinking', ttlSeconds: 90 }, client)
  } finally { process.stdout.write = original }
  assert.deepEqual(writes, [['server', 1, { ttlSeconds: 45 }], ['server', 0, { ttlSeconds: 45 }]])
  const results = events.filter(event => event.type === 'bot_state_result')
  assert.deepEqual(results.map(event => [event.operationId, event.succeeded, event.retryable]),
    [['a', true, false], ['b', true, false], ['c', false, false], ['d', false, false]])
})

test('the voice receive report timer runs only while a session counts, and restarts with the next one', async (t) => {
  const { countVoiceDiagnostic, resetVoiceReceiveState } = await import('./bridge.mjs')
  const live = new Set()
  const realSet = globalThis.setInterval
  const realClear = globalThis.clearInterval
  t.mock.method(globalThis, 'setInterval', (...args) => { const timer = realSet(...args); live.add(timer); return timer })
  t.mock.method(globalThis, 'clearInterval', (timer) => { live.delete(timer); realClear(timer) })
  const events = []
  const original = process.stdout.write
  process.stdout.write = (chunk) => { events.push(...String(chunk).trim().split('\n').map(line => JSON.parse(line))); return true }
  try {
    // Counters other tests left behind belong to no session here.
    resetVoiceReceiveState()
    live.clear()
    events.length = 0
    countVoiceDiagnostic('frame', 'speaker-1')
    countVoiceDiagnostic('frame', 'speaker-1')
    assert.equal(live.size, 1, 'the first counter of a session starts one report timer')
    resetVoiceReceiveState()
    assert.equal(live.size, 0, 'the detach report stops the timer')
    countVoiceDiagnostic('frame', 'speaker-2')
    assert.equal(live.size, 1, 'the next session starts it again')
    resetVoiceReceiveState()
    assert.equal(live.size, 0)
  } finally { process.stdout.write = original }
  assert.deepEqual(events.filter(event => event.type === 'diagnostic').map(event => event.message),
    ['voice receive: frame:speaker-1=2', 'voice receive: frame:speaker-2=1'])
})

test('voice receive repair fires for a stream with no frames or with speech the bot cannot decode', async () => {
  const { voiceReceiveNeedsRepair } = await import('./bridge.mjs')
  const base = { startedAt: 0, subscribedAt: 0 }
  // A working stream: frames keep arriving, silence included.
  assert.equal(voiceReceiveNeedsRepair({ ...base, now: 60_000, lastFrameAt: 59_980 }), null)
  // Just attached: not yet judged.
  assert.equal(voiceReceiveNeedsRepair({ ...base, now: 10_000 }), null)
  // No frame for 15 s since the subscription.
  assert.equal(voiceReceiveNeedsRepair({ ...base, now: 15_000 }), 'no-frames')
  assert.equal(voiceReceiveNeedsRepair({ ...base, now: 40_000, subscribedAt: 30_000 }), null)
  // The SFU reports speech, frames arrive, none reaches speech level for 8 s: undecryptable.
  assert.equal(voiceReceiveNeedsRepair({ ...base, now: 60_000, lastFrameAt: 59_990, lastLoudAt: 50_000,
    sfuSpeakingAt: 58_000 }), 'undecrypted')
  // Quiet and not speaking per the SFU: a silent person is not broken.
  assert.equal(voiceReceiveNeedsRepair({ ...base, now: 60_000, lastFrameAt: 59_990, lastLoudAt: 10_000,
    sfuSpeakingAt: 40_000 }), null)
  // Speaking and decoding: fine.
  assert.equal(voiceReceiveNeedsRepair({ ...base, now: 60_000, lastFrameAt: 59_990, lastLoudAt: 59_000,
    sfuSpeakingAt: 59_500 }), null)
})

test('a reply waits for dead air before it starts, and a room that never quiets still gets it', async () => {
  const { waitForVoiceDeadAir, validateVoiceCommand } = await import('./bridge.mjs')
  let clock = 0
  const sleep = async (ms) => { clock += ms }
  const run = (speakingUntil, lastSpeechAt) => waitForVoiceDeadAir({
    isCurrent: () => true, now: () => clock, sleep,
    speaking: () => clock < speakingUntil, lastSpeechAt: () => Math.min(clock, Math.max(lastSpeechAt, speakingUntil)),
  })
  clock = 10_000
  assert.equal(await run(0, 0), 'quiet')
  // Someone is talking: playback starts 700 ms after they stop.
  clock = 10_000
  assert.equal(await run(12_000, 0), 'waited')
  assert.ok(clock >= 12_700 && clock < 12_900, `started at ${clock}`)
  // Speech ended 300 ms ago: wait out the rest of the gap.
  clock = 10_000
  assert.equal(await run(0, 9_700), 'waited')
  assert.ok(clock >= 10_400 && clock < 10_600)
  // Never quiet: the answer still plays after 30 s.
  clock = 0
  assert.equal(await run(Number.POSITIVE_INFINITY, 0), 'timeout')
  assert.ok(clock >= 30_000 && clock < 30_200)
  // A room change while waiting ends the wait.
  assert.equal(await waitForVoiceDeadAir({ isCurrent: () => false }), 'interrupted')
  assert.equal(validateVoiceCommand({ type: 'voice_play', operationId: 'p', audioPath: '/a', scopeId: 's',
    conversationId: 'c', awaitQuiet: true }).awaitQuiet, true)
  assert.throws(() => validateVoiceCommand({ type: 'voice_status', operationId: 's', awaitQuiet: true }))
  assert.throws(() => validateVoiceCommand({ type: 'voice_play', operationId: 'p', audioPath: '/a', scopeId: 's',
    conversationId: 'c', awaitQuiet: 'yes' }))
  // More of the same reply may follow a play (incremental speech); only a play carries it.
  assert.equal(validateVoiceCommand({ type: 'voice_play', operationId: 'p', audioPath: '/a', scopeId: 's',
    conversationId: 'c', continues: true }).continues, true)
  assert.throws(() => validateVoiceCommand({ type: 'voice_status', operationId: 's', continues: true }))
  assert.throws(() => validateVoiceCommand({ type: 'voice_play', operationId: 'p', audioPath: '/a', scopeId: 's',
    conversationId: 'c', continues: 1 }))
})

test('the agent music command is validated again at the bridge boundary', () => {
  const base = { type: 'music', operationId: 'op', scopeId: 'server', conversationIds: ['room'], requesterTag: 'owner-a' }
  for (const command of [
    { ...base, action: 'play', query: 'bohemian rhapsody', when: 'next', requester: 'Kyle' },
    { ...base, action: 'playlist', url: 'https://www.youtube.com/playlist?list=PL1' },
    { ...base, action: 'volume', change: -2 },
    { ...base, action: 'volume', level: 10 },
    { ...base, action: 'remove', number: 4 },
    { ...base, action: 'status' },
    { ...base, action: 'search', query: 'chill jazz', kind: 'playlist' },
    { ...base, action: 'played', number: 1 }, { ...base, action: 'played', number: 10 },
  ]) assert.equal(validateMusicToolCommand(command), command)
  for (const command of [
    null, { ...base, action: 'stop' }, { ...base, action: 'play', when: 'soon' }, { ...base, operationId: '' , action: 'skip' },
    { ...base, scopeId: null, action: 'skip' }, { ...base, action: 'volume', level: 11 }, { ...base, action: 'volume', change: 1.5 },
    { ...base, action: 'remove', number: 1 }, { ...base, action: 'play', query: 'x'.repeat(201) },
    { ...base, action: 'played' }, { ...base, action: 'played', number: 0 }, { ...base, action: 'played', number: 11 },
    { ...base, action: 'play', query: 'a', requester: 'x'.repeat(65) },
    { ...base, action: 'search', query: 'a', kind: 'album' },
    { ...base, action: 'status', conversationIds: undefined }, { ...base, action: 'status', conversationIds: [] },
    { ...base, action: 'status', conversationIds: 'room' }, { ...base, action: 'status', conversationIds: [''] },
    { ...base, action: 'status', conversationIds: Array.from({ length: 101 }, (_, index) => `room-${index}`) },
    { ...base, action: 'status', requesterTag: undefined }, { ...base, action: 'status', requesterTag: 'x'.repeat(101) },
  ]) assert.throws(() => validateMusicToolCommand(command), /Invalid Cloak music command/)
})

test('the agent controls music only in a room its conversation is bound to, with the bot there', () => {
  const command = action => ({ action, scopeId: 'Server-1', conversationIds: ['room-a', 'Room-C'] })
  const refused = /not in this conversation's voice channel/
  // Every action that reads or changes the room's music, status included, needs the bot in a bound room.
  for (const action of ['play', 'playlist', 'pause', 'resume', 'skip', 'clear', 'shuffle', 'volume', 'remove', 'status']) {
    assert.equal(musicRoomRefusal({ serverId: 'server1', channelId: 'room-a' }, command(action)), null)
    assert.equal(musicRoomRefusal({ serverId: 'server1', channelId: 'roomc' }, command(action)), null)
    // Another owner's room in the same server, another server, or no voice session at all.
    assert.match(musicRoomRefusal({ serverId: 'server1', channelId: 'room-b' }, command(action)), refused)
    assert.match(musicRoomRefusal({ serverId: 'server2', channelId: 'room-a' }, command(action)), refused)
    assert.match(musicRoomRefusal(null, command(action)), refused)
  }
  // A search touches no room; played reads a track that played in one of the conversation's rooms, wherever the bot is now.
  assert.equal(musicRoomRefusal(null, command('search')), null)
  assert.equal(musicRoomRefusal(null, command('played')), null)
})

test('music status names only the requesters of the calling owner and of native commands', () => {
  const track = (title, requester, requesterTag) => ({ title, url: `https://youtu.be/${title}`, duration: 60, requester,
    ...(requesterTag ? { requesterTag } : {}) })
  const music = {
    nowPlaying: () => ({ ...track('current', 'Bob', 'owner-b'), elapsed: 5, state: 'playing' }),
    upcoming: () => [track('mine', 'Ann', 'owner-a'), track('native', 'Cat', null), track('theirs', 'Bob', 'owner-b')],
    recentFailures: () => [],
    recentlyPlayed: () => [{ ...track('earlier mine', 'Ann', 'owner-a'), channelId: 'rooma' },
      { ...track('elsewhere', 'Dan', null), channelId: 'roomb' }, { ...track('earlier theirs', 'Bob', 'owner-b'), channelId: 'rooma' }],
  }
  const state = musicState(music, { get: () => 6 }, 'server', true, 'owner-a', ['Room-A'])
  assert.equal(state.now_playing.title, 'current')
  assert.equal(state.now_playing.requested_by, undefined)
  assert.deepEqual(state.upcoming.map(item => [item.title, item.requested_by ?? null]),
    [['mine', 'Ann'], ['native', 'Cat'], ['theirs', null]])
  // Recently played lists only the tracks that played in the conversation's own rooms, numbered as played:N.
  assert.deepEqual(state.recently_played, [{ number: 1, title: 'earlier mine', length: '1:00', requested_by: 'Ann' },
    { number: 2, title: 'earlier theirs', length: '1:00' }])
  assert.doesNotMatch(JSON.stringify(state), /Bob|owner-|elsewhere/)
})

test('search candidates list YouTube Music songs with their artist, then playable YouTube videos', () => {
  assert.deepEqual(musicCandidates(
    [{ videoId: 'BSTsnWoslP4', title: 'Bohemian Rhapsody' }, { videoId: 'X5E-C93lhG0', title: null }],
    [{ title: 'Bohemian Rhapsody', author: 'Queen - Topic' }, { title: 'Bohemian Rhapsody (Live)', author: null }],
    [{ videoId: 'fJ9rUzIMcZQ', title: 'Queen – Bohemian Rhapsody', duration: 360, channel: 'Queen Official', views: 2 },
      { videoId: 'livestream1', title: 'Live', duration: null, channel: 'Radio', views: 1 },
      { videoId: 'toolongvid1', title: 'Ten hours', duration: 36_000, channel: null, views: null }]), [
    { source: 'youtube_music_song', title: 'Bohemian Rhapsody', artist: 'Queen - Topic', url: 'https://www.youtube.com/watch?v=BSTsnWoslP4' },
    { source: 'youtube_music_song', title: 'Bohemian Rhapsody (Live)', url: 'https://www.youtube.com/watch?v=X5E-C93lhG0' },
    { source: 'youtube_video', title: 'Queen – Bohemian Rhapsody', channel: 'Queen Official', length: '6:00', views: 2,
      url: 'https://www.youtube.com/watch?v=fJ9rUzIMcZQ' },
  ])
})

test('the voice stop command needs no room and carries no audio', () => {
  assert.doesNotThrow(() => validateVoiceCommand({ type: 'voice_stop', operationId: 'op' }))
  assert.throws(() => validateVoiceCommand({ type: 'voice_stop', operationId: 'op', audioPath: '/x.audio' }), /Unexpected/)
  assert.throws(() => validateVoiceCommand({ type: 'voice_stop', operationId: 'op', scopeId: 's', conversationId: 'c' }), /Unexpected/)
})

test('only the first play still waiting in the capture room can attest an unheard delivery', async () => {
  const interlock = new VoicePlaybackInterlock()
  const media = {}, connection = { serverId: 'server', channelId: 'channel' }
  const delivery = '28a5f1ce-81de-441e-92b2-9ce7d3d9108a'
  const command = { type: 'voice_play', operationId: 'play', scopeId: 'server', conversationId: 'channel',
    audioPath: '/spool/reply.audio', awaitQuiet: true, firstDeliveryId: delivery }
  assert.equal(validateVoiceCommand(command), command)
  assert.throws(() => validateVoiceCommand({ ...command, firstDeliveryId: 'not-a-delivery' }))
  assert.throws(() => validateVoiceCommand({ ...command, awaitQuiet: false }))
  const observe = () => interlock.unstartedDelivery(media, connection)
  assert.equal(observe(), null)
  await interlock.waitBeforeFirstAudio(command, media, async () => {
    assert.equal(observe(), delivery)
    assert.equal(interlock.unstartedDelivery({}, connection), null)
    assert.equal(interlock.unstartedDelivery(media, { ...connection, channelId: 'other' }), null)
    assert.equal(interlock.unstartedDelivery(media, { ...connection, serverId: 'other' }), null)
  })
  assert.equal(observe(), null)
  await assert.rejects(interlock.waitBeforeFirstAudio(command, media, async () => { throw new Error('left room') }))
  assert.equal(observe(), null)
  await interlock.waitBeforeFirstAudio({ ...command, firstDeliveryId: undefined }, media, async () => assert.equal(observe(), null))
})

test('a voice play received before a stop is stopped by it, even while it waits in the voice queue', async () => {
  const interlock = new VoicePlaybackInterlock()
  const queue = createBoundedSerialQueue(4)
  const seen = []
  const handle = async (command, received) => {
    seen.push([command.type, interlock.stoppedSince(received.stopMark ?? interlock.stopMark())])
  }
  // The server writes voice_play, then the stop word's voice_stop: the stop is handled at once, before the queue
  // reaches the play, which must still see it.
  const before = enqueueVoiceMedia(queue, interlock, { type: 'voice_play' }, handle)
  stopVoiceOutput({ music: null, interlock, media: null, decoder: null, nativeOwner: null })
  // A play received after the stop is a new reply and plays.
  const after = enqueueVoiceMedia(queue, interlock, { type: 'voice_play' }, handle)
  const join = enqueueVoiceMedia(queue, interlock, { type: 'voice_join' }, handle)
  await Promise.all([before, after, join])
  assert.deepEqual(seen, [['voice_play', true], ['voice_play', false], ['voice_join', false]])
})

test('leaving the room ends a reply that is still waiting for dead air or behind other voice work', async () => {
  const { waitForVoiceDeadAir } = await import('./bridge.mjs')
  const interlock = new VoicePlaybackInterlock()
  const queue = createBoundedSerialQueue(4)
  const seen = []
  let entered
  const waiting = new Promise(resolve => { entered = resolve })
  // The room never falls quiet: without the departure the wait lasts to its time limit.
  let clock = 0
  const sleep = ms => { clock += ms; return new Promise(resolve => setImmediate(resolve)) }
  const handle = async (command, received) => {
    if (command.type !== 'voice_play') { seen.push(command.type); return }
    seen.push(await waitForVoiceDeadAir({ now: () => clock, speaking: () => true, sleep,
      isCurrent: () => { entered(); return !interlock.departedSince(received.departureMark) } }))
  }
  const plays = [enqueueVoiceMedia(queue, interlock, { type: 'voice_play' }, handle),
    enqueueVoiceMedia(queue, interlock, { type: 'voice_play' }, handle)]
  await waiting
  // A reconnect or a key update keeps the reply that has not started.
  const mark = interlock.departureMark()
  interlock.interrupt(null)
  assert.equal(interlock.departedSince(mark), false)
  assert.deepEqual(seen, [])
  const generation = interlock.begin()
  let stops = 0
  interlock.depart({ player: { stop: () => stops++ } })
  const leave = enqueueVoiceMedia(queue, interlock, { type: 'voice_leave' }, handle)
  await Promise.all([...plays, leave])
  assert.deepEqual(seen, ['interrupted', 'interrupted', 'voice_leave'])
  // What is playing is interrupted as before, and a reply received after the departure is a new one.
  assert.equal(stops, 1)
  assert.equal(interlock.interrupted(generation), true)
  assert.equal(interlock.departedSince(interlock.departureMark()), false)
})

test('the voice stop word stops music, the playing reply or clip, its decoder and queued audio at once', (t) => {
  const interlock = new VoicePlaybackInterlock()
  const generation = interlock.begin()
  const mark = interlock.stopMark()
  const order = []
  const started = performance.now()
  let playerStoppedAt = null
  const stopped = stopVoiceOutput({
    music: { stopAll: () => { order.push('music'); return true } },
    interlock,
    media: { player: { stop: () => { order.push('player'); playerStoppedAt = performance.now() } } },
    decoder: { stop: () => order.push('decoder') },
    nativeOwner: { takeQueuedMs: () => { order.push('queue'); return 240 } },
  })
  const latency = playerStoppedAt - started
  t.diagnostic(`stop command to player stop: ${latency.toFixed(3)} ms`)
  // The queue goes first, so no track starts under the stop; buffered PCM is dropped last.
  assert.deepEqual(order, ['music', 'player', 'decoder', 'queue'])
  assert.deepEqual(stopped, { music: true, speech: true, droppedMs: 240 })
  // A stopped playback reports a stop, not a session change, and later playback is unaffected.
  assert.equal(interlock.stoppedSince(mark), true)
  assert.equal(interlock.interrupted(generation), true)
  assert.equal(interlock.stoppedSince(interlock.stopMark()), false)
  assert.ok(latency < 50, `stop took ${latency} ms`)
  // Nothing playing and no voice media: nothing to stop, no failure.
  assert.deepEqual(stopVoiceOutput({ music: null, interlock, media: null, decoder: null, nativeOwner: null }),
    { music: false, speech: false, droppedMs: 0 })
})
