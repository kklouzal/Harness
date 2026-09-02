import { createInterface } from 'node:readline'
import { fileURLToPath } from 'node:url'
import { createHash, randomUUID } from 'node:crypto'
import { lstat, readFile, writeFile } from 'node:fs/promises'
import { dirname, relative, resolve } from 'node:path'
import {
  ChannelType, Client, CloakActionError, CloakEmbedError, Op, VoiceMediaSession,
  assertCardMessage, encodeBotEmbed,
  channelTypeName, ffmpegResource,
  parseFileRefs, probeVoiceRuntime, userMention,
} from '@cloak-software/bot-sdk'

const MAX_LINE_BYTES = 8_388_608
const MAX_CONTENT_CHARS = 1_048_576
const MAX_INBOUND_CONTENT_CHARS = 20_000
const MAX_CONTROL_ARGUMENT_CHARS = 500
const MAX_VOICE_PARTICIPANTS = 10_000
const MAX_VOICE_AUDIO_BYTES = 25 * 1024 * 1024
const MAX_ATTACHMENT_BYTES = 10 * 1024 * 1024
const MAX_SEND_CHUNK_BYTES = 524_288
// The current SDK deliberately hides remote tracks. Flip this only when its
// supported receive callback is wired to the voice_utterance spool contract.
const VOICE_INPUT_AVAILABLE = false
const RECENT_SEND_MS = 30_000
const MAX_RECENT_SENDS = 10_000
const MAX_RECENT_MESSAGES = 1_000
const THREAD_RECOVERY_MAX_AGE_MS = 60_000
const THREAD_RECOVERY_CLOCK_SKEW_MS = 2_000
const FORUM_POLL_INTERVAL_MS = 2_000
const FORUM_INITIAL_LOOKBACK_MS = 60 * 60_000
const MAX_FORUM_TARGETS = 100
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
const LEGACY_ACTIVITY_REACTION_IDS = Object.freeze(Object.fromEntries(
  ALL_ACTIVITY_REACTIONS.map((reaction) => [reaction, reaction])))

export const REQUIRED_PERMISSIONS = Object.freeze([
  'view_text', 'message_send', 'embed_link', 'upload_file', 'send_in_thread', 'reaction_add',
  'message_read_history', 'commands', 'voice_connect', 'voice_speak',
])

let client = null
let stopping = false
let terminalFailure = false
let inputStarted = false
let sendChain = Promise.resolve()
let credentialToRedact = null
let mediaRoot = null
let voiceMedia = null
let forumPollTimer = null
let configureForumTargets = null
let activityReactionIds = null
const recentSends = []
const recentMessages = new Map()
let topologySequence = 0
let topologyObservedAt = 0

function emit(value) { process.stdout.write(`${JSON.stringify(value)}\n`) }

function safeError(reason) {
  let message = reason instanceof Error ? reason.message : String(reason ?? 'Unknown Cloak error')
  if (credentialToRedact) message = message.replaceAll(credentialToRedact, '[credential]')
  return message
    .replace(/\beyJ[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\b/g, '[credential]')
    .replace(/(?:[0-9a-f-]{8,}\.){2}[A-Za-z0-9_-]{8,}/gi, '[credential]')
    .slice(0, 1_000)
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
  return {
    type: 'ready',
    botId: user?.id,
    displayName: validString(user?.username) ? user.username : user?.id,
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

export function permissionsEnvelope(permissions) {
  const granted = (value) => permissions.administrator === true || value === true
  return {
    type: 'permissions',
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
    voiceSpeak: granted(permissions.voice_speak),
  }
}

function validString(value, maximum = 500) {
  return typeof value === 'string' && value.length > 0 && value.length <= maximum
}

function trimStableString(value, maximum) {
  return validString(value, maximum) && value.trim() === value
}

function validatePresentation(presentation) {
  if (presentation == null) return null
  const kinds = ['turn_result', 'command_result', 'question', 'notice']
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
        || !Array.isArray(question.choices) || question.choices.length < 2
        || question.choices.length > 12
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

export function parseStartup(value) {
  const tokenParts = typeof value?.token === 'string' ? value.token.split('.') : []
  if (!value || typeof value !== 'object' || !['runtime', 'verify'].includes(value.mode)
      || !validString(value.token, 8_192) || tokenParts.length !== 3
      || tokenParts.some((part) => !validString(part, 4_096))
      || /\s/.test(value.token) || !validString(value.keystorePath, 4_096)
      || !validString(value.mediaRoot, 4_096)) {
    throw new Error('Invalid Cloak bridge startup message.')
  }
  if (value.gatewayUrl != null
      && (!validString(value.gatewayUrl, 2_048)
          || !(value.gatewayUrl.startsWith('wss://')
               || value.allowInsecure === true && value.gatewayUrl.startsWith('ws://')))) {
    throw new Error('Cloak gateway URL must use wss:// (or ws:// with allowInsecure).')
  }
  return {
    mode: value.mode,
    token: value.token,
    keystorePath: value.keystorePath,
    mediaRoot: resolve(value.mediaRoot),
    gatewayUrl: value.gatewayUrl ?? undefined,
    allowInsecure: value.allowInsecure === true,
  }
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
      || command.attachments != null && !Array.isArray(command.attachments)
      || (command.attachments ?? []).length > 8
      || (command.attachments ?? []).some((attachment) => !attachment
          || !validString(attachment.path, 4_096)
          || !validString(attachment.fileName, 255)
          || !['file', 'image', 'video', 'audio'].includes(attachment.kind)
          || attachment.mediaType != null && !validString(attachment.mediaType, 200)
          || !Number.isSafeInteger(attachment.byteLength)
          || attachment.byteLength < 0 || attachment.byteLength > MAX_ATTACHMENT_BYTES)
      || (command.attachments ?? []).reduce(
        (total, attachment) => total + attachment.byteLength, 0) > 25 * 1024 * 1024) {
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

export function messageMutationEnvelope(event, kind, observationId = randomUUID()) {
  if (!event || !['edit', 'delete'].includes(kind)
      || !validString(event.messageId)
      || !validString(event.serverId)
      || !validString(event.channelId)
      || !validString(observationId, 100)
      || kind === 'edit' && typeof event.content !== 'string')
    throw inboundError('Cloak did not provide a valid message mutation.')
  let content = null
  if (kind === 'edit') {
    const attachments = inboundAttachments({ content: event.content })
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
    attachments: kind === 'edit' ? inboundAttachments({ content: event.content }) : [],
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
  if (!command || typeof command !== 'object'
      || !validString(command.indicatorId, 100)
      || !validString(command.scopeId)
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
      || !validString(command.conversationId)) {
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
  ].includes(kind) || !Number.isSafeInteger(now) || now < 0
      || now > 8_640_000_000_000_000)
    throw new Error('Invalid Cloak topology event kind.')
  const scopeId = value?.serverId ?? value?.id ?? null
  const conversationId = value?.channelId ?? value?.parentChannelId ?? null
  const subconversationId = value?.threadId ?? null
  const groupId = value?.groupId ?? null
  if (!validString(scopeId)
      || kind.startsWith('conversation_') && !validString(conversationId)
      || kind.startsWith('subconversation_')
          && (!validString(conversationId) || !validString(subconversationId))
      || kind === 'group_changed' && !validString(groupId))
    throw new Error('Invalid Cloak topology event identity.')
  topologySequence = topologySequence >= Number.MAX_SAFE_INTEGER ? 1 : topologySequence + 1
  const observedAt = Math.max(now, topologyObservedAt + 1)
  if (observedAt > 8_640_000_000_000_000)
    throw new Error('Invalid Cloak topology event timestamp.')
  topologyObservedAt = observedAt
  return {
    type: 'topology',
    eventKey: `topology:${kind}:${observedAt.toString(36)}:${topologySequence.toString(36)}`,
    kind, scopeId, conversationId, subconversationId, groupId,
    occurredAt: new Date(observedAt).toISOString(),
  }
}

export function validateActivityCommand(command) {
  if (!command || typeof command !== 'object'
      || !validString(command.activityId, 100)
      || !validString(command.scopeId)
      || !validString(command.conversationId)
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
  return command
}

export function validateVoiceCommand(command) {
  if (!command || typeof command !== 'object'
      || !validString(command.operationId, 100)
      || !['voice_status', 'voice_join', 'voice_leave', 'voice_play'].includes(command.type)) {
    throw new Error('Invalid Cloak voice command.')
  }
  if (command.type === 'voice_join') {
    if (!validString(command.scopeId) || !validString(command.conversationId))
      throw new Error('Invalid Cloak voice target.')
  } else if (command.type === 'voice_play') {
    if (!validString(command.audioPath, 4_096)
        || command.scopeId != null || command.conversationId != null)
      throw new Error('Invalid Cloak voice playback command.')
  } else if (command.scopeId != null || command.conversationId != null
      || command.audioPath != null) {
    throw new Error('Unexpected Cloak voice target.')
  }
  return command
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
  const canListen = voiceMedia?.scope === 'room' && VOICE_INPUT_AVAILABLE
  return {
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
    mediaReady: voiceMedia !== null,
    mediaState: voiceMedia === null ? 'unavailable'
      : canListen ? 'duplexReady' : 'publishReady',
    canListen,
    canSpeak: voiceMedia !== null,
  }
}

async function detachVoiceMedia() {
  const session = voiceMedia
  voiceMedia = null
  if (session) await session.detach()
}

async function attachVoiceMedia(connection) {
  await detachVoiceMedia()
  const runtime = await probeVoiceRuntime()
  if (!runtime?.available) throw new Error(runtime?.error ?? 'Cloak voice runtime is unavailable.')
  const voiceKey = await client.voiceKeys.acquireVoiceKey(connection.serverId)
  voiceMedia = await VoiceMediaSession.attach({
    url: connection.url,
    token: connection.token,
    botId: client.user.id,
    serverId: connection.serverId,
    voiceKey,
    keys: client.voiceKeys,
    deafened: connection.selfDeafened,
    sampleRate: 48_000,
    channels: 1,
  })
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

// Stable handoff for the SDK's forthcoming receive/utterance hook. The media
// callback owns VAD and WAV spooling; Core owns authorization, STT, admission,
// transcript durability, response generation, and deletion of this file.
export function voiceUtteranceEnvelope(input) {
  if (!input || typeof input !== 'object'
      || !validString(input.eventKey) || !validString(input.messageId)
      || !validString(input.scopeId) || !validString(input.conversationId)
      || !validString(input.userId)
      || input.userDisplayName != null && !validString(input.userDisplayName)
      || !validString(input.audioPath, 4_096)
      || !validString(input.mediaType, 100) || !input.mediaType.startsWith('audio/')
      || input.occurredAt != null && (!validString(input.occurredAt, 100)
          || !Number.isFinite(Date.parse(input.occurredAt))))
    throw new Error('Invalid Cloak voice utterance.')
  return { ...input, type: 'voice_utterance' }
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

export function activityReactionCleanupIds(resolvedIds = LEGACY_ACTIVITY_REACTION_IDS) {
  return [...new Set([
    ...ALL_ACTIVITY_REACTIONS.map((reaction) => resolvedIds[reaction]),
    ...ALL_ACTIVITY_REACTIONS,
  ])]
}

export function activityCounterReactionCleanupIds(
  resolvedIds = LEGACY_ACTIVITY_REACTION_IDS,
) {
  return [...new Set([
    ...ACTIVITY_COUNTER_REACTIONS.map((reaction) => resolvedIds[reaction]),
    ...ACTIVITY_COUNTER_REACTIONS,
  ])]
}

export function activityReactions(command, resolvedIds = LEGACY_ACTIVITY_REACTION_IDS) {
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
  const threadId = msg.isDM ? null : msg.threadId ?? null
  const conversationId = threadId === null ? msg.channelId : msg.threadParentId
  if (!validString(conversationId) || threadId !== null && !validString(threadId))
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
  }
}

export function inboundMentions(mentions) {
  if (!mentions || typeof mentions !== 'object') return []
  const result = []
  if (Array.isArray(mentions.userIds)) {
    for (const nativeId of mentions.userIds)
      if (validString(nativeId) && !result.some((item) => item.nativeId === nativeId))
        result.push({ kind: 'user', nativeId })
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
    seen.add(value.fileId)
    result.push({ nativeId: value.fileId, fileName: value.name,
      kind: cloakAttachmentKind(value.name), mediaType: null })
  }
  if (result.length > 8)
    throw inboundError('Cloak message has too many attachments.', 'too_many_attachments')
  return result
}

export function attachmentMessageContent(content, attachments) {
  if (typeof content !== 'string') return content
  for (const attachment of attachments) {
    content = content.replaceAll(
      `[file:${attachment.nativeId}:${attachment.fileName}]`, '')
  }
  content = content.trim()
  return content || (attachments.length > 0
    ? '[User sent attachment(s) without accompanying text.]' : content)
}

export function resolveThreadParent(msg, activeClient) {
  if (msg.isDM || msg.threadId == null || validString(msg.threadParentId)) return msg
  const parentId = activeClient.threadParent(msg.threadId)
  return validString(parentId) ? { ...msg, threadParentId: parentId } : msg
}

// Cloak 0.3.x documents thread messages on messageCreate, but the independent
// thread metadata firehose is also the authoritative activity signal. Recover
// the message at that activity timestamp so a missing/reordered messageCreate
// cannot make a forum post disappear. The freshness and timestamp bounds keep
// lifecycle-only updates from replaying an old thread history into Harness.
export function selectThreadRecoveryMessages(messages, thread, now = Date.now()) {
  if (!Array.isArray(messages) || !(thread?.lastActiveAt instanceof Date)) return []
  const activeAt = thread.lastActiveAt.getTime()
  if (!Number.isFinite(activeAt) || !Number.isFinite(now)
      || Math.abs(now - activeAt) > THREAD_RECOVERY_MAX_AGE_MS) return []
  return messages.filter((message) => {
    const createdAt = message?.createdAt instanceof Date ? message.createdAt.getTime() : NaN
    return Number.isFinite(createdAt)
      && Math.abs(createdAt - activeAt) <= THREAD_RECOVERY_CLOCK_SKEW_MS
  })
}

export function forumRecoveryBatch(messages, previous) {
  if (!Array.isArray(messages) || !Number.isFinite(previous))
    return { messages: [], newest: previous }
  const selected = []
  let newest = previous
  for (const message of messages) {
    const createdAt = message?.createdAt instanceof Date
      ? message.createdAt.getTime() : NaN
    if (!Number.isFinite(createdAt) || createdAt <= previous) continue
    newest = Math.max(newest, createdAt)
    selected.push(message)
  }
  return { messages: selected, newest }
}

export function forumPollingUnsupported(reason) {
  return reason instanceof CloakActionError
    && reason.opcode === Op.REQUEST_THREADS && reason.code === -3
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

export function controlEnvelope(msg, groupId, kind, argument = null) {
  return { ...inboundEnvelope(msg, groupId), kind, content: argument }
}

export function parseDirectControl(content) {
  if (typeof content !== 'string') return null
  const match = /^\/(new|stop|cancel|model|think|status|help)(?:\s+(.*))?\s*$/i.exec(content)
  if (!match) return null
  const name = match[1].toLowerCase()
  const argument = match[2]?.trim() || null
  if (argument !== null && argument.length > MAX_CONTROL_ARGUMENT_CHARS) return null
  if (!['model', 'think'].includes(name) && argument !== null) return null
  return { kind: name === 'new' ? 'start_fresh' : name === 'stop' ? 'cancel' : name,
    argument }
}

export function isRegisteredControlText(content) {
  return typeof content === 'string'
    && /^\/(?:new|stop|cancel|model|think|status|help)(?:\s|$)/i.test(content)
}

export function parseRecoveredServerControl(content) {
  if (!isRegisteredControlText(content)) return null
  return parseDirectControl(content) ?? { kind: 'help', argument: null }
}

function rememberSend(command) {
  const now = Date.now()
  while (recentSends.length && recentSends[0].at < now - RECENT_SEND_MS) recentSends.shift()
  if (recentSends.length >= MAX_RECENT_SENDS) recentSends.shift()
  recentSends.push({ deliveryId: command.deliveryId, at: now,
    serverId: command.scopeId ?? null, channelId: command.conversationId ?? null,
    threadId: command.threadId ?? null })
}

export function attributeRejection(rejection, sends = recentSends, now = Date.now()) {
  const eligible = sends.filter((candidate) => candidate.at >= now - RECENT_SEND_MS
    && (rejection.serverId === null || rejection.serverId === candidate.serverId)
    && (rejection.channelId === null || rejection.channelId === candidate.channelId
        || rejection.channelId === candidate.threadId))
  const ids = [...new Set(eligible.map((candidate) => candidate.deliveryId))]
  return ids.length === 1 ? ids[0] : null
}

export function splitForSend(content, maximumBytes = MAX_SEND_CHUNK_BYTES) {
  if (!validString(content, MAX_CONTENT_CHARS) || !Number.isInteger(maximumBytes)
      || maximumBytes < 1) throw new Error('Invalid Cloak outbound content.')
  const chunks = []
  let current = ''
  let currentBytes = 0
  for (const character of content) {
    const bytes = Buffer.byteLength(character, 'utf8')
    if (bytes > maximumBytes)
      throw new Error('Cloak outbound byte ceiling cannot contain one Unicode character.')
    if (currentBytes > 0 && currentBytes + bytes > maximumBytes) {
      chunks.push(current); current = ''; currentBytes = 0
    }
    current += character; currentBytes += bytes
  }
  if (current) chunks.push(current)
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

function questionDescription(question) {
  const lines = [question.prompt, '']
  question.choices.forEach((choice, index) => {
    lines.push(`${index + 1}. ${choice.label}${choice.description == null
      ? '' : ` — ${choice.description}`}`)
  })
  lines.push('', question.allowMultiple
    ? 'Reply with one or more numbers separated by commas.'
    : 'Reply with one number.')
  if (question.allowCustomResponse)
    lines.push('You may instead reply with a custom response.')
  return lines.join('\n')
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

export function cloakCardProjection(command, native = null) {
  validateSendCommand(command)
  const presentation = validatePresentation(command.presentation)
  if (presentation == null || command.conversationKind !== 'group'
      || command.threadId != null || (command.attachments ?? []).length > 0) return null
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
    ...(validString(command.groupId) ? { groupId: command.groupId } : {}),
    ...(native.mentions.length > 0 ? { mentions: native.mentions } : {}),
    ...(native.replyTo ? { replyTo: native.replyTo } : {}),
  }
  try {
    assertCardMessage(card)
    encodeBotEmbed(card.embed)
  } catch (reason) {
    if (reason instanceof CloakEmbedError) return null
    throw reason
  }
  return card
}

export function groupSendOptions(command, native = null) {
  const groupId = validString(command.groupId) ? command.groupId : null
  const threadId = validString(command.threadId) ? command.threadId : null
  const mentions = native?.mentions?.length > 0 ? native.mentions : null
  const replyTo = native?.replyTo ?? null
  return groupId === null && threadId === null && mentions === null && replyTo === null
    ? undefined : {
    ...(groupId === null ? {} : { groupId }),
    ...(threadId === null ? {} : { threadId }),
    ...(mentions === null ? {} : { mentions }),
    ...(replyTo === null ? {} : { replyTo }),
  }
}

function classifySendError(reason) {
  const error = safeError(reason)
  if (/no conversation key|key.*not.*available|key acquisition/i.test(error))
    return { outcome: 'retryable', error }
  if (reason && typeof reason === 'object' && Number.isInteger(reason.code))
    return { outcome: 'rejected', error, rejectionCode: reason.code }
  if (Number.isInteger(reason?.status)
      && (reason.status === 0 || reason.status === 429 || reason.status >= 500))
    return { outcome: 'retryable', error }
  return { outcome: 'failed', error }
}

async function readOutboundAttachment(attachment) {
  const path = resolve(attachment.path)
  const rel = relative(mediaRoot, path)
  if (!rel || rel.startsWith('..') || resolve(mediaRoot, rel) !== path)
    throw new Error('Cloak outbound attachment escaped its private spool.')
  const stat = await lstat(path)
  if (!stat.isFile() || stat.isSymbolicLink() || stat.size !== attachment.byteLength
      || stat.size > MAX_ATTACHMENT_BYTES)
    throw new Error('Cloak outbound attachment spool is invalid.')
  const bytes = await readFile(path)
  if (bytes.length !== attachment.byteLength)
    throw new Error('Cloak outbound attachment changed while being read.')
  return { name: attachment.fileName, bytes,
    ...(attachment.mediaType == null ? {} : { contentType: attachment.mediaType }) }
}

async function handleSend(command) {
  if (!client?.user) throw new Error('Cloak client is not ready.')
  validateSendCommand(command)
  let dispatched = false
  let remembered = false
  const rememberDispatch = () => {
    if (!remembered) { rememberSend(command); remembered = true }
  }
  try {
    const native = nativeSendProjection(command)
    const card = command.conversationKind === 'group'
      && client.can('embed_link', command.scopeId)
      ? cloakCardProjection(command, native)
      : null
    if (card) {
      rememberDispatch()
      await client.sendCard(command.scopeId, command.conversationId, card)
      dispatched = true
      emit({ type: 'send_result', deliveryId: command.deliveryId, outcome: 'indeterminate' })
      return
    }
    const chunks = splitForSend(native.content)
    const attachments = command.attachments ?? []
    let index = 0
    if (attachments.length > 0) {
      const file = await readOutboundAttachment(attachments[0])
      rememberDispatch()
      if (command.conversationKind === 'direct') {
        await client.sendFileDM(command.targetUserId, file, {
          text: chunks[0], ...(native.replyTo ? { replyTo: native.replyTo } : {}),
        })
      } else {
        await client.sendFile(command.scopeId, command.conversationId, file, {
          ...(groupSendOptions(command, native) ?? {}), text: chunks[0],
        })
      }
      dispatched = true
      index = 1
    }
    for (; index < chunks.length; index++) {
      const chunk = chunks[index]
      const first = index === 0 ? native : null
      rememberDispatch()
      if (command.conversationKind === 'direct') {
        await client.sendDM(command.targetUserId, chunk,
          first?.replyTo ? { replyTo: first.replyTo } : undefined)
      } else {
        await client.send(command.scopeId, command.conversationId, chunk,
          groupSendOptions(command, first))
      }
      dispatched = true
    }
    for (let attachmentIndex = 1; attachmentIndex < attachments.length;
      attachmentIndex++) {
      const file = await readOutboundAttachment(attachments[attachmentIndex])
      rememberDispatch()
      if (command.conversationKind === 'direct')
        await client.sendFileDM(command.targetUserId, file)
      else
        await client.sendFile(command.scopeId, command.conversationId, file,
          groupSendOptions(command))
      dispatched = true
    }
    emit({ type: 'send_result', deliveryId: command.deliveryId, outcome: 'indeterminate' })
  } catch (reason) {
    emit({ type: 'send_result', deliveryId: command.deliveryId,
      ...(dispatched
        ? { outcome: 'indeterminate', error: `A multi-part Cloak send may be partial: ${safeError(reason)}` }
        : classifySendError(reason)) })
  }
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

async function handleAttachmentDownload(command) {
  try {
    if (!client?.user) throw new Error('Cloak client is not ready.')
    validateAttachmentCommand(command)
    const { bytes } = await client.downloadAttachment(
      command.nativeId, command.scopeId ?? null)
    if (!Buffer.isBuffer(bytes) || bytes.length > MAX_ATTACHMENT_BYTES)
      throw Object.assign(new Error('Cloak attachment exceeds the Harness size limit.'),
        { permanent: true })
    const path = resolve(mediaRoot, `${command.operationId}.attachment`)
    await writeFile(path, bytes, { flag: 'wx', mode: 0o600 })
    emit({ type: 'attachment_result', operationId: command.operationId,
      succeeded: true, retryable: false, byteLength: bytes.length })
  } catch (reason) {
    emit({ type: 'attachment_result', operationId: command?.operationId ?? null,
      succeeded: false, retryable: reason?.permanent === true
        ? false : attachmentErrorRetryable(reason), error: safeError(reason) })
  }
}

async function handleTyping(command) {
  try {
    if (!client?.user) throw new Error('Cloak client is not ready.')
    validateTypingCommand(command)
    if (command.threadId != null)
      throw new Error('Cloak does not expose thread-scoped typing indicators.')
    await client.sendTyping(command.scopeId, command.conversationId,
      command.isTyping, validString(command.groupId) ? command.groupId : undefined)
    emit({ type: 'typing_result', indicatorId: command.indicatorId, succeeded: true })
  } catch (reason) {
    emit({ type: 'typing_result', indicatorId: command?.indicatorId ?? null,
      succeeded: false, error: safeError(reason) })
  }
}

async function handleChannelResolve(command) {
  try {
    if (!client?.user) throw new Error('Cloak client is not ready.')
    validateChannelResolveCommand(command)
    const channels = await client.fetchChannels(command.scopeId)
    const channel = channels.find((candidate) => candidate.id === command.conversationId)
    if (!channel) {
      const error = new Error('Cloak channel was not found or is not visible to this bot.')
      error.retryable = false
      throw error
    }
    emit({ type: 'channel_result', operationId: command.operationId,
      succeeded: true, retryable: false, channel: channelEnvelope(channel) })
  } catch (reason) {
    emit({ type: 'channel_result', operationId: command?.operationId ?? null,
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
  const leftThreadId = left?.threadId ?? null
  const rightThreadId = right?.threadId ?? null
  const leftConversationId = leftThreadId === null ? left?.channelId : left?.threadParentId
  const rightConversationId = rightThreadId === null ? right?.channelId : right?.threadParentId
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
  const messages = await client.fetchMessages(
    command.scopeId, command.conversationId,
    activityHistoryOptions(command))
  const message = selectActivityHistoryMessage(command, messages)
  const recovered = activityMessageCacheEntry(
    message, cached, true)
  if (cached) recentMessages.delete(command.messageId)
  else if (recentMessages.size >= MAX_RECENT_MESSAGES)
    recentMessages.delete(recentMessages.keys().next().value)
  recentMessages.set(command.messageId, recovered)
  return recovered
}

export function activityHistoryOptions(command) {
  return {
    ...(command.occurredAt == null
      ? {} : { around: new Date(command.occurredAt) }),
    limit: 100,
    ...(command.threadId == null ? {} : { threadId: command.threadId }),
    ...(validString(command.groupId) ? { groupId: command.groupId } : {}),
  }
}

export function matchesActivityMessage(command, message) {
  const threadId = message?.threadId ?? null
  const conversationId = threadId === null ? message?.channelId : message?.threadParentId
  return message != null && message.isDM === false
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
  message, state, desiredReactions,
  reservedReactions = ALL_ACTIVITY_REACTIONS,
  counterReactions = ACTIVITY_COUNTER_REACTIONS,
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
        ...counterReactions, ...ALL_ACTIVITY_REACTIONS]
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
    emit({ type: 'activity_result', activityId: command?.activityId ?? null,
      succeeded: false, retryable: reason?.retryable !== false,
      error: safeError(reason) })
  }
}

async function handleVoice(command) {
  try {
    if (!client?.user) throw new Error('Cloak client is not ready.')
    validateVoiceCommand(command)
    if (command.type === 'voice_join') {
      const current = client.voiceConnection()
      if (current && (current.serverId !== command.scopeId
          || current.channelId !== command.conversationId)) {
        await detachVoiceMedia(); await client.leaveVoice()
      }
      if (!client.voiceConnection()) {
        await client.joinVoice(command.scopeId, command.conversationId,
          { muted: false, deafened: !VOICE_INPUT_AVAILABLE })
      } else await client.setVoiceSelfState({
        muted: false, deafened: !VOICE_INPUT_AVAILABLE,
      })
      try { await attachVoiceMedia(client.voiceConnection()) }
      catch (reason) { emit({ type: 'error', error: safeError(reason) }) }
      await client.refreshVoiceRoster(command.scopeId)
    } else if (command.type === 'voice_leave') {
      await detachVoiceMedia(); await client.leaveVoice()
    } else if (command.type === 'voice_play') {
      if (!voiceMedia) throw new Error('Cloak voice media is not attached.')
      const audioPath = await validateVoiceAudioPath(command.audioPath)
      await voiceMedia.player.play(ffmpegResource(audioPath, {
        sampleRate: 48_000, channels: 1,
      }))
    }
    emit({ type: 'voice_result', operationId: command.operationId,
      succeeded: true, session: voiceSessionEnvelope(client) })
  } catch (reason) {
    emit({ type: 'voice_result', operationId: command?.operationId ?? null,
      succeeded: false, error: safeError(reason) })
  }
}

async function shutdown(exitCode = 0) {
  if (stopping) return
  stopping = true
  if (forumPollTimer) clearTimeout(forumPollTimer)
  forumPollTimer = null
  configureForumTargets = null
  const activeClient = client
  client = null
  activityReactionIds = null
  try { await detachVoiceMedia() } catch (reason) {
    emit({ type: 'error', error: safeError(reason) }); exitCode = 1
  }
  if (activeClient?.voiceConnection()) {
    try { await activeClient.leaveVoice() } catch (reason) {
      emit({ type: 'error', error: safeError(reason) }); exitCode = 1
    }
  }
  try { if (activeClient) await activeClient.destroy() } catch (reason) {
    emit({ type: 'error', error: safeError(reason) }); exitCode = 1
  }
  process.exitCode = exitCode
  // stdin is intentionally kept open by the supervising Harness process. Close
  // our side after flushing SDK keys so verify/fatal/stop modes can actually exit.
  process.stdin.destroy()
}

async function quiesce() {
  if (forumPollTimer) clearTimeout(forumPollTimer)
  forumPollTimer = null
  configureForumTargets = null
  const activeClient = client
  client = null
  activityReactionIds = null
  try { await detachVoiceMedia() } catch (reason) {
    emit({ type: 'error', error: safeError(reason) })
  }
  try { if (activeClient) await activeClient.destroy() } catch (reason) {
    emit({ type: 'error', error: safeError(reason) })
  }
}

async function start(raw) {
  const config = parseStartup(raw)
  credentialToRedact = config.token
  mediaRoot = config.mediaRoot
  activityReactionIds = null
  const activeClient = new Client({
    token: config.token, keystorePath: config.keystorePath,
    ...(config.gatewayUrl ? { url: config.gatewayUrl } : {}),
    ...(config.allowInsecure ? { allowInsecure: true } : {}),
    requiredPermissions: REQUIRED_PERMISSIONS,
  })
  client = activeClient
  const emitControl = (msg, kind, argument = null) => {
    if (msg.authorId === activeClient.user?.id) return
    if (argument !== null && !validString(argument, MAX_CONTROL_ARGUMENT_CHARS)) {
      emit({ type: 'dropped', reason: 'control_argument_too_large',
        eventKey: `message:${msg.messageId}` })
      return
    }
    msg = resolveThreadParent(msg, activeClient)
    try {
      const envelope = controlEnvelope(
        msg, activeClient.messageLocation(msg.messageId)?.groupId, kind, argument)
      if (!msg.isDM) rememberMessage(msg)
      emit(envelope)
    } catch (reason) {
      emit({ type: 'dropped', reason: reason?.dropReason ?? 'invalid_inbound',
        eventKey: validString(msg.messageId) ? `message:${msg.messageId}` : null })
    }
  }
  const register = (name, description, kind = name, option = null) =>
    activeClient.commands.register(
      { name, description, ...(option ? { options: [option] } : {}) },
      (context) => emitControl(context.message, kind, option ? context.getString(option.name) : null))
  register('new', 'Start a fresh Harness conversation', 'start_fresh')
  register('stop', 'Stop the active Harness response', 'cancel')
  register('cancel', 'Cancel the active Harness response')
  register('model', 'Show or select the Harness model', 'model',
    { name: 'model', description: 'Exact provider model ID; omit to show models',
      type: 'string', required: false })
  register('think', 'Show or select the thinking level', 'think',
    { name: 'level', description: 'Exact thinking level; use default to reset',
      type: 'string', required: false })
  register('status', 'Show the current Harness conversation status')
  register('help', 'Show available Harness commands')
  activeClient.on('commandError', ({ name, error, message, reason }) => {
    if (reason === 'parse' && message && !message.isDM) {
      emitControl(message, 'help')
      return
    }
    emit({ type: 'error', error: safeError(
      `Cloak /${name ?? 'unknown'} command ${reason ?? 'handler'} failed: ${safeError(error)}`) })
  })
  activeClient.on('error', (reason) => emit({ type: 'error', error: safeError(reason) }))
  activeClient.on('reconnecting', ({ attempt, delayMs }) =>
    emit({ type: 'lifecycle', status: 'reconnecting', attempt, delayMs }))
  activeClient.on('reconnected', () => {
    // The account-level base presence is persisted; reconnect liveness alone
    // restores the displayed online state, so do not write the status again.
    emit({ type: 'lifecycle', status: 'ready' })
  })
  activeClient.on('disconnect', (reason) => {
    if (stopping || terminalFailure) return
    const terminal = terminalDisconnectEnvelope(reason)
    if (terminal) {
      terminalFailure = true
      emit(terminal)
      void quiesce()
    } else emit({ type: 'lifecycle', status: 'disconnected', error: safeError(reason) })
  })
  activeClient.on('permissionsUpdate', (permissions) => emit(permissionsEnvelope(permissions)))
  const emitTopology = (kind, value) => {
    try { emit(topologyEnvelope(kind, value)) }
    catch (reason) { emit({ type: 'error', error: safeError(reason) }) }
  }
  activeClient.on('guildCreate', (guild) => emitTopology('scope_available', guild))
  activeClient.on('guildDelete', (guild) => emitTopology('scope_unavailable', guild))
  activeClient.on('serverUpdate', (event) => emitTopology('scope_changed', event))
  activeClient.on('serverDelete', (event) => emitTopology('scope_unavailable', event))
  activeClient.on('channelCreate', (event) =>
    emitTopology('conversation_available', event))
  activeClient.on('channelUpdate', (event) =>
    emitTopology('conversation_changed', event))
  activeClient.on('channelDelete', (event) =>
    emitTopology('conversation_unavailable', event))
  activeClient.on('groupCreate', (event) => emitTopology('group_changed', event))
  activeClient.on('groupUpdate', (event) => emitTopology('group_changed', event))
  activeClient.on('groupDelete', (event) => emitTopology('group_changed', event))
  activeClient.on('threadDelete', (event) =>
    emitTopology('subconversation_unavailable', event))
  const releaseDisconnectedVoiceMedia = () => {
    sendChain = sendChain.then(detachVoiceMedia)
      .catch((reason) => emit({ type: 'error', error: safeError(reason) }))
  }
  activeClient.on('voiceLeave', (event) => {
    if (event.userId === activeClient.user?.id) releaseDisconnectedVoiceMedia()
  })
  activeClient.on('voiceDisconnect', releaseDisconnectedVoiceMedia)
  activeClient.on('voiceKeyUpdate', ({ serverId }) => {
    const connection = activeClient.voiceConnection()
    if (!voiceMedia || !connection || connection.serverId !== serverId) return
    sendChain = sendChain.then(async () => {
      try { await voiceMedia.setVoiceKey(activeClient.voiceKeys.getVoiceKey(serverId)) }
      catch (reason) {
        emit({ type: 'error', error: safeError(reason) })
        const channelId = connection.channelId
        await detachVoiceMedia()
        await activeClient.leaveVoice()
        const replacement = await activeClient.joinVoice(serverId, channelId, {
          muted: false, deafened: !VOICE_INPUT_AVAILABLE,
        })
        await attachVoiceMedia(replacement)
      }
    }).catch((reason) => emit({ type: 'error', error: safeError(reason) }))
  })
  activeClient.on('sendRejected', (rejection) => emit({
    type: 'send_rejected', deliveryId: attributeRejection(rejection),
    attribution: 'best_effort', code: rejection.code,
    error: safeError(rejection.message), serverId: rejection.serverId,
    channelId: rejection.channelId,
  }))
  const ingestMessage = (msg, recovered = false) => {
    if (msg.authorId === activeClient.user?.id || msg.command) return false
    if (!msg.content) {
      emit({ type: 'dropped', reason: 'empty_or_undecryptable',
        eventKey: validString(msg.messageId) ? `message:${msg.messageId}` : null })
      return false
    }
    msg = resolveThreadParent(msg, activeClient)
    const groupId = activeClient.messageLocation(msg.messageId)?.groupId
    const directControl = msg.isDM ? parseDirectControl(msg.content) : null
    if (directControl) {
      emitControl(msg, directControl.kind, directControl.argument); return true
    }
    if (msg.isDM && isRegisteredControlText(msg.content)) {
      emitControl(msg, 'help'); return true
    }
    // A registered server command with invalid arguments has no msg.command.
    // Its commandError event follows a live messageCreate and emits help. A
    // history-recovered command has no later callback, so reproduce the same
    // semantic control directly instead of silently discarding it.
    if (!msg.isDM && isRegisteredControlText(msg.content)) {
      if (recovered) {
        const control = parseRecoveredServerControl(msg.content)
        emitControl(msg, control.kind, control.argument)
        return true
      }
      return false
    }
    try {
      const envelope = inboundEnvelope(msg, groupId)
      if (!msg.isDM) rememberMessage(msg, recovered)
      emit(envelope)
      return true
    } catch (reason) {
      emit({ type: 'dropped', reason: reason?.dropReason ?? 'invalid_inbound',
        eventKey: validString(msg.messageId) ? `message:${msg.messageId}` : null })
      return false
    }
  }
  const recoverThreadActivity = async (thread) => {
    if (!validString(thread?.serverId) || !validString(thread?.parentChannelId)
        || !validString(thread?.threadId) || !(thread.lastActiveAt instanceof Date)) return
    const messages = await activeClient.fetchMessages(
      thread.serverId, thread.parentChannelId,
      { around: thread.lastActiveAt, limit: 10, threadId: thread.threadId })
    for (const message of selectThreadRecoveryMessages(messages, thread)) {
      if (recentMessages.has(message.messageId)) continue
      ingestMessage({ ...message, threadId: thread.threadId,
        threadParentId: thread.parentChannelId }, true)
    }
  }
  activeClient.on('messageCreate', ingestMessage)
  activeClient.on('messageUpdate', (event) => {
    try { emit(messageMutationEnvelope(event, 'edit')) }
    catch (reason) {
      emit({ type: 'dropped', reason: reason?.dropReason ?? 'invalid_message_edit',
        eventKey: validString(event?.messageId) ? `message_edit:${event.messageId}` : null })
    }
  })
  activeClient.on('messageDelete', (event) => {
    try {
      emit(messageMutationEnvelope(event, 'delete'))
      recentMessages.delete(event.messageId)
    } catch (reason) {
      emit({ type: 'dropped', reason: reason?.dropReason ?? 'invalid_message_delete',
        eventKey: validString(event?.messageId) ? `message_delete:${event.messageId}` : null })
    }
  })
  activeClient.on('threadUpdate', recoverThreadActivity)
  activeClient.on('threadUpdate', (event) =>
    emitTopology('subconversation_changed', event))
  activeClient.on('systemMessage', (event) => {
    if (event.type !== 'thread_created' || !validString(event.threadId)) return
    // The starter row can land immediately after the system row. Give that
    // transaction a brief moment; the normal threadUpdate path remains the
    // retry when the post is created in multiple frames.
    setTimeout(() => void recoverThreadActivity({
      serverId: event.serverId,
      parentChannelId: event.channelId,
      threadId: event.threadId,
      lastActiveAt: new Date(),
    }).catch((reason) => emit({ type: 'error', error: safeError(reason) })), 250)
  })
  const forumTargets = new Map()
  let forumPollRunning = false
  const scheduleForumPoll = (delay = FORUM_POLL_INTERVAL_MS) => {
    if (stopping || forumPollTimer || forumTargets.size === 0) return
    forumPollTimer = setTimeout(() => {
      forumPollTimer = null
      void pollForums()
    }, delay)
    forumPollTimer.unref?.()
  }
  const pollForums = async () => {
    if (forumPollRunning || stopping || !activeClient.user) return
    forumPollRunning = true
    try {
      for (const target of forumTargets.values()) {
        if (target.unsupported) continue
        let recovered = 0
        try {
          const page = await activeClient.fetchThreads(
            target.scopeId, target.conversationId,
            { includeArchived: true, limit: 50 })
          for (const thread of page.threads) {
            if (!(thread.lastActiveAt instanceof Date)) continue
            const activeAt = thread.lastActiveAt.getTime()
            if (!Number.isFinite(activeAt)) continue
            const previous = target.threadCursors.get(thread.threadId)
              ?? target.initialFloor
            if (activeAt <= previous) {
              target.threadCursors.set(thread.threadId, Math.max(previous, activeAt))
              continue
            }
            const messages = await activeClient.fetchMessages(
              target.scopeId, target.conversationId, {
                after: new Date(previous), limit: 100, threadId: thread.threadId,
              })
            // Advance only through rows we actually observed. Thread metadata
            // can commit before its history row, and `after` returns the oldest
            // bounded page first; jumping directly to lastActiveAt would lose
            // either race-delayed rows or the rest of a backlog over 100 rows.
            const batch = forumRecoveryBatch(messages, previous)
            for (const message of batch.messages) {
              if (recentMessages.has(message.messageId)) continue
              if (ingestMessage({ ...message, threadId: thread.threadId,
                threadParentId: target.conversationId }, true)) recovered++
            }
            target.threadCursors.set(thread.threadId, batch.newest)
          }
          if (!target.reported || recovered > 0) emit({
            type: 'forum_poll', scopeId: target.scopeId,
            conversationId: target.conversationId,
            threadCount: page.threads.length, recoveredCount: recovered,
          })
          target.reported = true
          target.lastError = null
        } catch (reason) {
          const error = safeError(reason)
          const unsupported = forumPollingUnsupported(reason)
          if (target.lastError !== error) emit({
            type: 'forum_poll', scopeId: target.scopeId,
            conversationId: target.conversationId, error, unsupported,
          })
          target.lastError = error
          target.unsupported = unsupported
        }
      }
    } finally {
      forumPollRunning = false
      scheduleForumPoll()
    }
  }
  configureForumTargets = (command) => {
    validateForumTargetsCommand(command)
    const desired = new Set(command.targets.map(
      (target) => JSON.stringify([target.scopeId, target.conversationId])))
    for (const key of forumTargets.keys())
      if (!desired.has(key)) forumTargets.delete(key)
    for (const target of command.targets) {
      const key = JSON.stringify([target.scopeId, target.conversationId])
      if (!forumTargets.has(key)) forumTargets.set(key, {
        ...target,
        initialFloor: Date.now() - FORUM_INITIAL_LOOKBACK_MS,
        threadCursors: new Map(), reported: false, lastError: null,
        unsupported: false,
      })
    }
    if (forumPollTimer) clearTimeout(forumPollTimer)
    forumPollTimer = null
    scheduleForumPoll(0)
  }
  await activeClient.login()
  // Publish once for the initial runtime login. The SDK persists the base
  // status, and its reconnect loop retains the same live session semantics.
  await publishRuntimePresence(activeClient, config.mode)
  activityReactionIds = resolveActivityReactionIds(await activeClient.fetchEmojis())
  emit(readyEnvelope(activeClient.user))
  if (config.mode === 'runtime') void attachmentCapabilityEnvelope(activeClient).then(emit)
  scheduleForumPoll(0)
  if (config.mode === 'verify') await shutdown(0)
}

if (process.argv[1] && fileURLToPath(import.meta.url) === resolve(process.argv[1])) {
  const lines = createInterface({ input: process.stdin, crlfDelay: Infinity })
  lines.on('line', (line) => {
    if (Buffer.byteLength(line, 'utf8') > MAX_LINE_BYTES) {
      emit({ type: 'fatal', error: 'Cloak bridge input exceeded its size limit.' }); void shutdown(1); return
    }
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
        if (terminalFailure) void quiesce()
        else void shutdown(1)
      })
    } else if (value?.type === 'stop') void shutdown(0)
    else if (value?.type === 'send') {
      sendChain = sendChain.then(() => handleSend(value)).catch((reason) => emit({
        type: 'send_result', deliveryId: value?.deliveryId ?? null,
        outcome: 'failed', error: safeError(reason),
      }))
    } else if (value?.type === 'typing') {
      sendChain = sendChain.then(() => handleTyping(value)).catch((reason) => emit({
        type: 'typing_result', indicatorId: value?.indicatorId ?? null,
        succeeded: false, error: safeError(reason),
      }))
    } else if (value?.type === 'channel_resolve') {
      sendChain = sendChain.then(() => handleChannelResolve(value)).catch((reason) => emit({
        type: 'channel_result', operationId: value?.operationId ?? null,
        succeeded: false, retryable: true, error: safeError(reason),
      }))
    } else if (value?.type === 'attachment_download') {
      sendChain = sendChain.then(() => handleAttachmentDownload(value)).catch((reason) => emit({
        type: 'attachment_result', operationId: value?.operationId ?? null,
        succeeded: false, retryable: true, error: safeError(reason),
      }))
    } else if (value?.type === 'forum_targets') {
      try { configureForumTargets?.(value) }
      catch (reason) { emit({ type: 'fatal', error: safeError(reason) }); void shutdown(1) }
    } else if (value?.type === 'activity') {
      sendChain = sendChain.then(() => handleActivity(value)).catch((reason) => emit({
        type: 'activity_result', activityId: value?.activityId ?? null,
        succeeded: false, retryable: true, error: safeError(reason),
      }))
    } else if (['voice_status', 'voice_join', 'voice_leave', 'voice_play'].includes(value?.type)) {
      sendChain = sendChain.then(() => handleVoice(value)).catch((reason) => emit({
        type: 'voice_result', operationId: value?.operationId ?? null,
        succeeded: false, error: safeError(reason),
      }))
    }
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
