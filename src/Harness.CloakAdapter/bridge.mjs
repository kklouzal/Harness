import { createInterface } from 'node:readline'
import { fileURLToPath } from 'node:url'
import { resolve } from 'node:path'
import { Client } from '@cloak-software/bot-sdk'

const MAX_LINE_BYTES = 8_388_608
const MAX_CONTENT_CHARS = 1_048_576
const MAX_SEND_CHUNK_BYTES = 524_288
const RECENT_SEND_MS = 30_000
const MAX_RECENT_MESSAGES = 1_000
const FORUM_POST_ENTER = 751
const ACTIVITY_PHASE_REACTIONS = Object.freeze({
  seen: '👀', thinking: '🧠', using_tools: '🛠️', compacting: '🗜️', responding: '✍️',
})
const ACTIVITY_DIGITS = Object.freeze(['0️⃣', '1️⃣', '2️⃣', '3️⃣', '4️⃣', '5️⃣', '6️⃣', '7️⃣', '8️⃣', '9️⃣'])
const DELAY_REACTION = '⏳'
const OVERFLOW_REACTION = '➕'
const ALL_ACTIVITY_REACTIONS = Object.freeze([
  ...Object.values(ACTIVITY_PHASE_REACTIONS), DELAY_REACTION,
  ...ACTIVITY_DIGITS.slice(1), OVERFLOW_REACTION,
])

let client = null
let stopping = false
let inputStarted = false
let sendChain = Promise.resolve()
let credentialToRedact = null
const recentSends = []
const recentMessages = new Map()
const messageSubconversations = new Map()

function emit(value) { process.stdout.write(`${JSON.stringify(value)}\n`) }

function safeError(reason) {
  let message = reason instanceof Error ? reason.message : String(reason ?? 'Unknown Cloak error')
  if (credentialToRedact) message = message.replaceAll(credentialToRedact, '[credential]')
  return message.replace(/(?:[0-9a-f-]{8,}\.){2}[A-Za-z0-9_-]{8,}/gi, '[credential]').slice(0, 1_000)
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

export function readyEnvelope(user) {
  return {
    type: 'ready',
    botId: user?.id,
    displayName: validString(user?.username) ? user.username : user?.id,
  }
}

function validString(value, maximum = 500) {
  return typeof value === 'string' && value.length > 0 && value.length <= maximum
}

const sameCloakId = (left, right) => String(left).replaceAll('-', '').toLowerCase()
  === String(right).replaceAll('-', '').toLowerCase()

export function parseStartup(value) {
  const tokenParts = typeof value?.token === 'string' ? value.token.split('.') : []
  if (!value || typeof value !== 'object' || !['runtime', 'verify'].includes(value.mode)
      || !validString(value.token, 8_192) || tokenParts.length !== 3
      || tokenParts.some((part) => !validString(part, 4_096))
      || /\s/.test(value.token) || !validString(value.keystorePath, 4_096)) {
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
      || command.threadId != null && !validString(command.threadId)) {
    throw new Error('Invalid Cloak send command.')
  }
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

export function activityReactions(command) {
  validateActivityCommand(command)
  const desired = []
  if (command.phase != null) desired.push(ACTIVITY_PHASE_REACTIONS[command.phase])
  if (command.isProviderDelayed) desired.push(DELAY_REACTION)
  if (command.activeSubagentCount > 0 && command.activeSubagentCount < 10)
    desired.push(ACTIVITY_DIGITS[command.activeSubagentCount])
  else if (command.activeSubagentCount >= 10)
    desired.push(ACTIVITY_DIGITS[9], OVERFLOW_REACTION)
  return desired
}

export function inboundEnvelope(msg, groupId, threadId = null) {
  return {
    type: 'inbound', eventKey: `message:${msg.messageId}`, kind: 'message',
    messageId: msg.messageId, scopeId: msg.serverId, conversationId: msg.channelId,
    threadId, conversationKind: msg.isDM ? 'direct' : 'group',
    userId: msg.authorId, userDisplayName: msg.authorName || null,
    content: describeUnavailableAttachments(msg.content),
    occurredAt: msg.createdAt instanceof Date ? msg.createdAt.toISOString() : null,
    groupId: groupId ?? null,
  }
}

// Cloak's first-party clients encode attachments in message text, but the public
// bot SDK cannot fetch their encrypted bytes yet. Keep the provider-specific token
// out of Core and tell the agent exactly what is unavailable. When Cloak exposes
// bot file transfer this parser feeds the neutral attachment transport seam.
export function describeUnavailableAttachments(content) {
  if (typeof content !== 'string') return content
  return content.replace(/\[file:([^:\]\s]+):([^\]\r\n]+)\]/g,
    (_token, _nativeId, fileName) => {
      const kind = cloakAttachmentKind(fileName)
      return `[Cloak ${kind} attachment “${fileName}” is not available to bots with the current Cloak SDK.]`
    })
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

export function controlEnvelope(msg, groupId, kind, argument = null, threadId = null) {
  return { ...inboundEnvelope(msg, groupId, threadId), kind, content: argument }
}

export function observeRawMessage(frame, locations = messageSubconversations) {
  if (!Array.isArray(frame) || frame[0] !== 1
      || !validString(frame[5]) || !validString(frame[24])) return null
  const messageId = String(frame[5])
  const parentId = validString(frame[11]) ? String(frame[11]) : null
  const nativeId = String(frame[24])
  if (parentId != null && sameCloakId(nativeId, parentId)) return null
  if (locations.has(messageId)) locations.delete(messageId)
  else if (locations.size >= MAX_RECENT_MESSAGES)
    locations.delete(locations.keys().next().value)
  locations.set(messageId, nativeId)
  return { messageId, nativeSubconversationId: nativeId }
}

export async function enterSubconversation(activeClient, command) {
  if (!validString(command.threadId)) return
  const reply = await activeClient.raw.request(
    [FORUM_POST_ENTER, command.scopeId, command.conversationId, command.threadId],
    FORUM_POST_ENTER,
    { serverId: command.scopeId, channelId: command.conversationId,
      ...(validString(command.groupId) ? { groupId: command.groupId } : {}),
      timeoutMs: 8_000 },
  )
  const values = Array.isArray(reply) ? reply : [reply]
  const code = Number(values[0])
  if (!Number.isFinite(code) || code < 0)
    throw new Error(`Cloak rejected forum post selection (code ${values[0]}).`)
  if (values[1] != null && !sameCloakId(values[1], command.threadId))
    throw new Error('Cloak selected a different forum post than requested.')
}

export function parseDirectControl(content) {
  if (typeof content !== 'string') return null
  const match = /^\/(new|stop|cancel|model|think|status|help)(?:\s+(.*))?\s*$/i.exec(content)
  if (!match) return null
  const name = match[1].toLowerCase()
  const argument = match[2]?.trim() || null
  if (!['model', 'think'].includes(name) && argument !== null) return null
  return { kind: name === 'new' ? 'start_fresh' : name === 'stop' ? 'cancel' : name,
    argument }
}

function rememberSend(command) {
  const now = Date.now()
  while (recentSends.length && recentSends[0].at < now - RECENT_SEND_MS) recentSends.shift()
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

function classifySendError(reason) {
  const error = safeError(reason)
  if (/no conversation key|key.*not.*available|key acquisition/i.test(error))
    return { outcome: 'retryable', error }
  if (reason && typeof reason === 'object' && Number.isInteger(reason.code))
    return { outcome: 'rejected', error, rejectionCode: reason.code }
  return { outcome: 'failed', error }
}

async function handleSend(command) {
  if (!client?.user) throw new Error('Cloak client is not ready.')
  validateSendCommand(command)
  rememberSend(command)
  let dispatched = false
  try {
    const chunks = splitForSend(command.content)
    for (const chunk of chunks) {
      if (command.conversationKind === 'direct') {
        await client.sendDM(command.targetUserId, chunk)
      } else {
        await enterSubconversation(client, command)
        await client.send(command.scopeId, command.conversationId, chunk,
          validString(command.groupId) ? { groupId: command.groupId } : undefined)
      }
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

async function handleTyping(command) {
  try {
    if (!client?.user) throw new Error('Cloak client is not ready.')
    validateTypingCommand(command)
    await enterSubconversation(client, command)
    await client.sendTyping(command.scopeId, command.conversationId,
      command.isTyping, validString(command.groupId) ? command.groupId : undefined)
    emit({ type: 'typing_result', indicatorId: command.indicatorId, succeeded: true })
  } catch (reason) {
    emit({ type: 'typing_result', indicatorId: command?.indicatorId ?? null,
      succeeded: false, error: safeError(reason) })
  }
}

function rememberMessage(msg, threadId = null) {
  const previous = recentMessages.get(msg.messageId)
  if (previous) recentMessages.delete(msg.messageId)
  else if (recentMessages.size >= MAX_RECENT_MESSAGES)
    recentMessages.delete(recentMessages.keys().next().value)
  // Reconnect/redelivery refreshes the actionable SDK Message but retains the
  // bot-owned reaction set already applied by this bridge process.
  recentMessages.set(msg.messageId, {
    message: msg, threadId, applied: previous?.applied ?? new Set(),
  })
}

async function resolveActivityMessage(command) {
  const cached = recentMessages.get(command.messageId)
  if (cached) {
    if (!matchesActivityMessage(command, cached.message, cached.threadId))
      throw new Error('Cloak activity target does not match the observed source message.')
    return cached
  }
  const messages = await client.fetchMessages(
    command.scopeId, command.conversationId,
    { ...(command.occurredAt == null
        ? {} : { around: new Date(command.occurredAt) }), limit: 100,
      ...(validString(command.groupId) ? { groupId: command.groupId } : {}) })
  const message = messages.find((candidate) =>
    matchesActivityMessage(command, candidate, command.threadId ?? null))
  if (!message) throw new Error('Cloak could not find the activity message in channel history.')
  const recovered = { message, threadId: command.threadId ?? null, applied: null }
  if (recentMessages.size >= MAX_RECENT_MESSAGES)
    recentMessages.delete(recentMessages.keys().next().value)
  recentMessages.set(command.messageId, recovered)
  return recovered
}

export function matchesActivityMessage(command, message, threadId = null) {
  return message != null && message.isDM === false
    && message.messageId === command.messageId
    && message.serverId === command.scopeId
    && message.channelId === command.conversationId
    && (command.threadId ?? null) === threadId
    && message.authorId === command.userId
}

function convergedReactionError(reason, adding) {
  return reason && typeof reason === 'object'
    && (adding ? reason.code === -6 : reason.code === -3 || reason.code === -7)
}

export async function reconcileActivityReactions(message, current, desiredReactions) {
  const desired = new Set(desiredReactions)
  const removals = (current == null ? ALL_ACTIVITY_REACTIONS : [...current])
    .filter((reaction) => !desired.has(reaction))
  for (const reaction of removals) {
    try { await message.unreact(reaction) }
    catch (reason) { if (!convergedReactionError(reason, false)) throw reason }
  }
  for (const reaction of desired) {
    if (current?.has(reaction)) continue
    try { await message.react(reaction) }
    catch (reason) { if (!convergedReactionError(reason, true)) throw reason }
  }
  return desired
}

async function handleActivity(command) {
  try {
    if (!client?.user) throw new Error('Cloak client is not ready.')
    const desired = activityReactions(command)
    await enterSubconversation(client, command)
    const recovered = await resolveActivityMessage(command)
    recovered.applied = await reconcileActivityReactions(
      recovered.message, recovered.applied, desired)
    emit({ type: 'activity_result', activityId: command.activityId, succeeded: true })
  } catch (reason) {
    emit({ type: 'activity_result', activityId: command?.activityId ?? null,
      succeeded: false, error: safeError(reason) })
  }
}

async function shutdown(exitCode = 0) {
  if (stopping) return
  stopping = true
  try { if (client) await client.destroy() } catch (reason) {
    emit({ type: 'error', error: safeError(reason) }); exitCode = 1
  }
  process.exitCode = exitCode
  // stdin is intentionally kept open by the supervising Harness process. Close
  // our side after flushing SDK keys so verify/fatal/stop modes can actually exit.
  process.stdin.destroy()
}

async function start(raw) {
  const config = parseStartup(raw)
  credentialToRedact = config.token
  client = new Client({
    token: config.token, keystorePath: config.keystorePath,
    ...(config.gatewayUrl ? { url: config.gatewayUrl } : {}),
    ...(config.allowInsecure ? { allowInsecure: true } : {}),
    requiredPermissions: ['view_text', 'message_send', 'reaction_add', 'message_read_history'],
  })
  const emitControl = (msg, kind, argument = null) => {
    if (msg.authorId === client.user?.id) return
    emit(controlEnvelope(msg, client.messageLocation(msg.messageId)?.groupId,
      kind, argument, messageSubconversations.get(msg.messageId) ?? null))
  }
  const register = (name, description, kind = name, option = null) =>
    client.commands.register({ name, description, ...(option ? { options: [option] } : {}) },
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
  client.on('error', (reason) => emit({ type: 'error', error: safeError(reason) }))
  client.on('raw', (frame) => { observeRawMessage(frame) })
  client.on('reconnecting', ({ attempt, delayMs }) =>
    emit({ type: 'lifecycle', status: 'reconnecting', attempt, delayMs }))
  client.on('reconnected', () => emit({ type: 'lifecycle', status: 'ready' }))
  client.on('disconnect', (reason) =>
    emit({ type: 'lifecycle', status: 'disconnected', error: safeError(reason) }))
  client.on('permissionsUpdate', ({ serverId, view_text, message_send,
    reaction_add, message_read_history }) => emit({
    type: 'permissions', serverId, viewText: view_text, messageSend: message_send,
    reactionAdd: reaction_add, messageReadHistory: message_read_history,
  }))
  client.on('sendRejected', (rejection) => emit({
    type: 'send_rejected', deliveryId: attributeRejection(rejection),
    attribution: 'best_effort', code: rejection.code,
    error: safeError(rejection.message), serverId: rejection.serverId,
    channelId: rejection.channelId,
  }))
  client.on('messageCreate', (msg) => {
    if (msg.authorId === client.user?.id || msg.command || !msg.content) return
    const threadId = msg.isDM ? null : messageSubconversations.get(msg.messageId) ?? null
    if (!msg.isDM) rememberMessage(msg, threadId)
    const groupId = client.messageLocation(msg.messageId)?.groupId
    const directControl = msg.isDM ? parseDirectControl(msg.content) : null
    if (directControl) {
      emit(controlEnvelope(msg, groupId, directControl.kind,
        directControl.argument, threadId)); return
    }
    if (msg.content.length > MAX_CONTENT_CHARS) {
      emit({ type: 'dropped', reason: 'content_too_large', eventKey: `message:${msg.messageId}` }); return
    }
    emit(inboundEnvelope(msg, groupId, threadId))
  })
  client.once('ready', async () => {
    emit(readyEnvelope(client.user))
    if (config.mode === 'verify') await shutdown(0)
  })
  await client.login()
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
        emit(fatalEnvelope(reason)); void shutdown(1)
      })
    } else if (value?.type === 'stop') void shutdown(0)
    else if (value?.type === 'send') {
      sendChain = sendChain.then(() => handleSend(value)).catch((reason) => emit({
        type: 'send_result', deliveryId: value?.deliveryId ?? null,
        outcome: 'failed', error: safeError(reason),
      }))
    } else if (value?.type === 'typing') {
      // Both operations move Cloak's selection cursor, so keep their
      // select-then-action sequences ordered through one local chain.
      sendChain = sendChain.then(() => handleTyping(value)).catch((reason) => emit({
        type: 'typing_result', indicatorId: value?.indicatorId ?? null,
        succeeded: false, error: safeError(reason),
      }))
    } else if (value?.type === 'activity') {
      sendChain = sendChain.then(() => handleActivity(value)).catch((reason) => emit({
        type: 'activity_result', activityId: value?.activityId ?? null,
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
