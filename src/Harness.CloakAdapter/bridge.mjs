import { createInterface } from 'node:readline'
import { fileURLToPath } from 'node:url'
import { resolve } from 'node:path'
import { Client } from '@cloak-software/bot-sdk'

const MAX_LINE_BYTES = 8_388_608
const MAX_CONTENT_CHARS = 1_048_576
const MAX_SEND_CHUNK_BYTES = 524_288
const RECENT_SEND_MS = 30_000

let client = null
let stopping = false
let inputStarted = false
let sendChain = Promise.resolve()
let credentialToRedact = null
const recentSends = []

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
      || command.threadId != null) {
    throw new Error('Invalid Cloak send command.')
  }
  if (command.conversationKind === 'direct') {
    if (!validString(command.targetUserId) || command.scopeId != null
        || command.groupId != null) throw new Error('Invalid direct Cloak delivery target.')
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
      || command.groupId != null && !validString(command.groupId)
      || typeof command.isTyping !== 'boolean') {
    throw new Error('Invalid Cloak typing command.')
  }
  return command
}

export function inboundEnvelope(msg, groupId) {
  return {
    type: 'inbound', eventKey: `message:${msg.messageId}`, kind: 'message',
    messageId: msg.messageId, scopeId: msg.serverId, conversationId: msg.channelId,
    threadId: null, conversationKind: msg.isDM ? 'direct' : 'group',
    userId: msg.authorId, userDisplayName: msg.authorName || null, content: msg.content,
    occurredAt: msg.createdAt instanceof Date ? msg.createdAt.toISOString() : null,
    groupId: groupId ?? null,
  }
}

function freshEnvelope(msg, groupId) {
  return { ...inboundEnvelope(msg, groupId), kind: 'start_fresh', content: null }
}

function rememberSend(command) {
  const now = Date.now()
  while (recentSends.length && recentSends[0].at < now - RECENT_SEND_MS) recentSends.shift()
  recentSends.push({ deliveryId: command.deliveryId, at: now,
    serverId: command.scopeId ?? null, channelId: command.conversationId ?? null })
}

export function attributeRejection(rejection, sends = recentSends, now = Date.now()) {
  const eligible = sends.filter((candidate) => candidate.at >= now - RECENT_SEND_MS
    && (rejection.serverId === null || rejection.serverId === candidate.serverId)
    && (rejection.channelId === null || rejection.channelId === candidate.channelId))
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
    await client.sendTyping(command.scopeId, command.conversationId,
      command.isTyping, validString(command.groupId) ? command.groupId : undefined)
    emit({ type: 'typing_result', indicatorId: command.indicatorId, succeeded: true })
  } catch (reason) {
    emit({ type: 'typing_result', indicatorId: command?.indicatorId ?? null,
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
    requiredPermissions: ['view_text', 'message_send'],
  })
  const emitFresh = (msg) => {
    if (msg.authorId === client.user?.id) return
    emit(freshEnvelope(msg, client.messageLocation(msg.messageId)?.groupId))
  }
  client.commands.register(
    { name: 'new', description: 'Start a fresh Harness conversation' },
    (context) => emitFresh(context.message))
  client.on('error', (reason) => emit({ type: 'error', error: safeError(reason) }))
  client.on('reconnecting', ({ attempt, delayMs }) =>
    emit({ type: 'lifecycle', status: 'reconnecting', attempt, delayMs }))
  client.on('reconnected', () => emit({ type: 'lifecycle', status: 'ready' }))
  client.on('disconnect', (reason) =>
    emit({ type: 'lifecycle', status: 'disconnected', error: safeError(reason) }))
  client.on('permissionsUpdate', ({ serverId, view_text, message_send }) =>
    emit({ type: 'permissions', serverId, viewText: view_text, messageSend: message_send }))
  client.on('sendRejected', (rejection) => emit({
    type: 'send_rejected', deliveryId: attributeRejection(rejection),
    attribution: 'best_effort', code: rejection.code,
    error: safeError(rejection.message), serverId: rejection.serverId,
    channelId: rejection.channelId,
  }))
  client.on('messageCreate', (msg) => {
    if (msg.authorId === client.user?.id || msg.command || !msg.content) return
    const groupId = client.messageLocation(msg.messageId)?.groupId
    if (msg.isDM && msg.content.trim().toLowerCase() === '/new') {
      emit(freshEnvelope(msg, groupId)); return
    }
    if (msg.content.length > MAX_CONTENT_CHARS) {
      emit({ type: 'dropped', reason: 'content_too_large', eventKey: `message:${msg.messageId}` }); return
    }
    emit(inboundEnvelope(msg, groupId))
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
