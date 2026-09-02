import test from 'node:test'
import assert from 'node:assert/strict'
import { spawn } from 'node:child_process'
import { once } from 'node:events'
import { CloakActionError, Op } from '@cloak-software/bot-sdk'
import {
  attributeRejection,
  activityCounterReactionCleanupIds,
  activityMessageCacheEntry,
  activityReactionCleanupIds,
  activityReactions,
  activityHistoryOptions,
  channelEnvelope,
  controlEnvelope,
  createActivityReactionState,
  cloakAttachmentKind,
  cloakCardProjection,
  attachmentMessageContent,
  fatalEnvelope,
  forumRecoveryBatch,
  forumPollingUnsupported,
  groupSendOptions,
  inboundAttachments,
  inboundEnvelope,
  nativeSendProjection,
  isRegisteredControlText,
  matchesActivityMessage,
  messageMutationEnvelope,
  parseStartup,
  parseDirectControl,
  parseRecoveredServerControl,
  permissionsEnvelope,
  publishRuntimePresence,
  readyEnvelope,
  reconcileActivityReactions,
  REQUIRED_PERMISSIONS,
  resolveActivityReactionIds,
  resolveThreadParent,
  reusableActivityMessage,
  sameActivityMessageIdentity,
  selectActivityHistoryMessage,
  selectThreadRecoveryMessages,
  splitForSend,
  shouldStopAfterStartupFailure,
  terminalDisconnectEnvelope,
  topologyEnvelope,
  validateAttachmentCommand,
  validateSendCommand,
  validateChannelResolveCommand,
  validateForumTargetsCommand,
  validateActivityCommand,
  validateTypingCommand,
  validateVoiceCommand,
  voiceSessionEnvelope,
  voiceUtteranceEnvelope,
} from './bridge.mjs'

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

test('Cloak attachment kinds use a conservative safe fallback', () => {
  assert.equal(cloakAttachmentKind('photo.webp'), 'image')
  assert.equal(cloakAttachmentKind('movie.MP4'), 'video')
  assert.equal(cloakAttachmentKind('voice.opus'), 'audio')
  assert.equal(cloakAttachmentKind('active.svg'), 'file')
  assert.equal(cloakAttachmentKind('notes'), 'file')
})

test('startup rejects insecure gateways unless explicitly enabled', () => {
  assert.throws(() => parseStartup({ mode: 'runtime', token: 'not-a-token',
    keystorePath: '/state/keys.json', mediaRoot: '/tmp/media' }), /Invalid Cloak bridge startup/)
  assert.throws(() => parseStartup({ mode: 'runtime', token: 'a..secret',
    keystorePath: '/state/keys.json', mediaRoot: '/tmp/media' }), /Invalid Cloak bridge startup/)
  assert.equal(parseStartup({ mode: 'runtime', token: 'a.b.secret',
    keystorePath: '/state/keys.json', mediaRoot: '/tmp/media', gatewayUrl: null }).gatewayUrl, undefined)
  assert.throws(() => parseStartup({ mode: 'runtime', token: 'a.b.secret',
    keystorePath: '/state/keys.json', mediaRoot: '/tmp/media', gatewayUrl: 'ws://cloak.local:2001' }), /must use wss/)
  assert.equal(parseStartup({ mode: 'runtime', token: 'a.b.secret',
    keystorePath: '/state/keys.json', mediaRoot: '/tmp/media', gatewayUrl: 'ws://cloak.local:2001',
    allowInsecure: true }).gatewayUrl, 'ws://cloak.local:2001')
})

test('permission manifest covers every enabled Cloak capability', () => {
  assert.deepEqual([...REQUIRED_PERMISSIONS], [
    'view_text', 'message_send', 'embed_link', 'upload_file', 'send_in_thread', 'reaction_add',
    'message_read_history', 'commands', 'voice_connect', 'voice_speak',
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
})

test('administrator grants satisfy every required effective permission', () => {
  const permissions = permissionsEnvelope({
    serverId: 'server', administrator: true, view_text: false,
    message_send: false, send_in_thread: false, reaction_add: false,
    message_read_history: false, commands: false,
    voice_connect: false,
    voice_speak: false,
  })
  assert.equal(permissions.viewText, true)
  assert.equal(permissions.messageSend, true)
  assert.equal(permissions.embedLink, true)
  assert.equal(permissions.uploadFile, true)
  assert.equal(permissions.sendInThread, true)
  assert.equal(permissions.reactionAdd, true)
  assert.equal(permissions.messageReadHistory, true)
  assert.equal(permissions.commands, true)
  assert.equal(permissions.voiceConnect, true)
  assert.equal(permissions.voiceSpeak, true)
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
  assert.throws(() => messageMutationEnvelope({
    messageId: 'message', serverId: 'server', channelId: 'channel', content: '',
  }, 'edit'), /empty, undecryptable/)
})

test('typing commands require an exact server-channel target and boolean state', () => {
  const command = { indicatorId: 'indicator', scopeId: 'server',
    conversationId: 'channel', groupId: 'group', isTyping: true }
  assert.equal(validateTypingCommand(command), command)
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

test('forum polling advances only through history rows actually observed', () => {
  const previous = Date.parse('2026-09-01T00:00:00Z')
  const first = { messageId: 'first', createdAt: new Date(previous + 1) }
  const second = { messageId: 'second', createdAt: new Date(previous + 2) }
  const batch = forumRecoveryBatch([
    { messageId: 'old', createdAt: new Date(previous) },
    first,
    { messageId: 'invalid', createdAt: null },
    second,
  ], previous)
  assert.deepEqual(batch.messages, [first, second])
  assert.equal(batch.newest, previous + 2)
  assert.deepEqual(forumRecoveryBatch([], previous), { messages: [], newest: previous })
})

test('forum polling stops only on the SDK exact unsupported-channel verdict', () => {
  assert.equal(forumPollingUnsupported(new CloakActionError(
    Op.REQUEST_THREADS, -3, 'not a text channel')), true)
  assert.equal(forumPollingUnsupported(new CloakActionError(
    Op.REQUEST_THREADS, -2, 'not visible')), false)
  assert.equal(forumPollingUnsupported(new Error('not a text channel')), false)
})

test('activity history recovery scopes thread targets to their parent channel', () => {
  const threaded = activityHistoryOptions({
    occurredAt: '2026-09-01T00:00:00Z', threadId: 'post', groupId: 'group',
  })
  assert.equal(threaded.threadId, 'post')
  assert.equal(threaded.groupId, 'group')
  assert.equal(threaded.limit, 100)
  assert.equal(threaded.around.toISOString(), '2026-09-01T00:00:00.000Z')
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
  assert.throws(() => validateVoiceCommand({
    type: 'voice_leave', operationId: 'operation', scopeId: 'server',
  }), /Unexpected/)
  assert.equal(validateVoiceCommand({
    type: 'voice_play', operationId: 'operation', audioPath: '/tmp/media/a.wav',
  }).audioPath, '/tmp/media/a.wav')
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
})

test('future voice receive hook has one bounded provider-neutral handoff', () => {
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

test('activity commands map phases, delay, digits, and overflow exactly', () => {
  const command = { activityId: 'activity', scopeId: 'server', conversationId: 'channel',
    groupId: 'group', messageId: 'message', userId: 'user',
    occurredAt: '2026-01-02T03:04:05Z', phase: 'thinking',
    isProviderDelayed: false, activeSubagentCount: 0 }
  assert.equal(validateActivityCommand(command), command)
  assert.deepEqual(activityReactions(command), ['🧠'])
  assert.deepEqual(activityReactions({ ...command, phase: 'using_tools',
    isProviderDelayed: true, activeSubagentCount: 3 }), ['🛠️', '⏳', '3️⃣'])
  assert.deepEqual(activityReactions({ ...command, phase: null,
    activeSubagentCount: 10 }), ['9️⃣', '➕'])
  assert.deepEqual(activityReactions({ ...command, phase: null,
    activeSubagentCount: 0 }), [])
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
})

test('activity reactions canonicalize numeric Cloak catalog IDs to wire strings', () => {
  const ids = resolveActivityReactionIds(activityEmojiCatalog())
  const command = { activityId: 'activity', scopeId: 'server', conversationId: 'channel',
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
    activityId: 'activity', scopeId: 'server', conversationId: 'channel',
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

test('unknown recovered activity preserves catalog statuses while converging counters and legacy IDs', async () => {
  const ids = resolveActivityReactionIds(activityEmojiCatalog())
  const removed = []
  const added = []
  const state = createActivityReactionState(true)
  const applied = await reconcileActivityReactions({
    unreact: async (reaction) => {
      removed.push(reaction)
      if (reaction === '👀') throw Object.assign(new Error('already absent'), { code: -7 })
    },
    react: async (reaction) => added.push(reaction),
  }, state, [ids['🧠'], ids['2️⃣']], activityReactionCleanupIds(ids),
    activityCounterReactionCleanupIds(ids))
  assert.equal(removed.includes(ids['👀']), false)
  assert.equal(removed.includes(ids['✍️']), false)
  assert.equal(removed.includes(ids['1️⃣']), true)
  assert.equal(removed.includes(ids['2️⃣']), false)
  assert.equal(removed.includes('👀'), true)
  assert.equal(removed.includes('✍️'), true)
  assert.equal(removed.includes('1️⃣'), true)
  assert.equal(removed.includes('➕'), true)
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
  }, state, [], ['mapped', 'legacy'], [])
  assert.deepEqual(removed,
    ['known', 'possibly-added', 'possibly-removed', 'mapped', 'legacy'])
  assert.deepEqual([...state.knownPresent], [])
  assert.deepEqual([...state.knownAbsent],
    ['known', 'possibly-added', 'possibly-removed', 'mapped', 'legacy'])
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
    activityId: 'activity', scopeId: 'server', conversationId: 'channel',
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

test('inbound content is bounded after native attachment references are removed', () => {
  const base = {
    authorId: 'user', authorName: 'User', messageId: 'message', serverId: 'server',
    channelId: 'channel', isDM: false, threadId: null, threadParentId: null,
    createdAt: null,
  }
  assert.throws(() => inboundEnvelope({ ...base, content: 'x'.repeat(20_001) }, null),
    /ingress limit/)
  try {
    inboundEnvelope({ ...base, content: 'x'.repeat(20_001) }, null)
    assert.fail('expected oversized content')
  } catch (reason) {
    assert.equal(reason.dropReason, 'content_too_large')
  }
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
  assert.equal(groupSendOptions({ groupId: null, threadId: null }), undefined)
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
})

test('semantic questions render numbered multi-select and custom-response guidance', () => {
  const command = {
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
      },
    },
  }
  const card = cloakCardProjection(command)
  assert.match(card.embed.description, /1\. Staging — Internal validation/)
  assert.match(card.embed.description, /one or more numbers separated by commas/)
  assert.match(card.embed.description, /custom response/)
  assert.equal(card.embed.footer.text, 'Context utilization unavailable')
})

test('Cloak rich messages fall back to canonical text on unsupported targets or oversized answers', () => {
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
  assert.equal(cloakCardProjection({ ...base, threadId: 'thread' }), null)
  assert.equal(cloakCardProjection({ ...base, conversationKind: 'direct', scopeId: null,
    targetUserId: 'user' }), null)
  assert.equal(cloakCardProjection({ ...base,
    attachments: [{ path: '/tmp/file', fileName: 'file', kind: 'file',
      mediaType: null, byteLength: 1 }] }), null)
  assert.equal(cloakCardProjection({ ...base, presentation: { ...presentation,
    sections: [{ ...presentation.sections[0], content: 'a'.repeat(2_049) }] } }), null)
  assert.equal(cloakCardProjection({ ...base, presentation: { ...presentation,
    sections: [{ ...presentation.sections[0], content: '\u0001'.repeat(2_039) }] } }), null)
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
    occurredAt: '2026-09-01T12:00:00.000Z', content: 'context' })
  assert.deepEqual(event.mentions, [
    { kind: 'user', nativeId: 'bot' }, { kind: 'here', nativeId: null },
  ])
  assert.equal(event.attachments[0].kind, 'image')
  assert.equal(attachmentMessageContent(`[file:${fileId}:image.png]`,
    inboundAttachments({ content: '', attachments: [{ fileId, name: 'image.png' }] })),
  '[User sent attachment(s) without accompanying text.]')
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

test('channel controls translate Cloak syntax into provider-neutral operations', () => {
  assert.deepEqual(parseDirectControl('/new'), { kind: 'start_fresh', argument: null })
  assert.deepEqual(parseDirectControl('/STOP'), { kind: 'cancel', argument: null })
  assert.deepEqual(parseDirectControl('/cancel'), { kind: 'cancel', argument: null })
  assert.deepEqual(parseDirectControl('/model provider/model name'),
    { kind: 'model', argument: 'provider/model name' })
  assert.deepEqual(parseDirectControl('/think high'), { kind: 'think', argument: 'high' })
  assert.deepEqual(parseDirectControl('/status'), { kind: 'status', argument: null })
  assert.deepEqual(parseDirectControl('/help'), { kind: 'help', argument: null })
  assert.equal(parseDirectControl('/new extra'), null)
  assert.deepEqual(parseRecoveredServerControl('/status'), {
    kind: 'status', argument: null,
  })
  assert.deepEqual(parseRecoveredServerControl('/new extra'), {
    kind: 'help', argument: null,
  })
  assert.equal(parseRecoveredServerControl('ordinary message'), null)
  assert.equal(parseDirectControl('/unknown'), null)
  assert.equal(parseDirectControl(`/model ${'x'.repeat(501)}`), null)
  assert.equal(isRegisteredControlText('/new extra'), true)
  assert.equal(isRegisteredControlText('/model'), true)
  assert.equal(isRegisteredControlText('/model-name'), false)
  assert.equal(isRegisteredControlText('/unknown'), false)

  const msg = { content: '/model next', authorId: 'user', authorName: 'User',
    messageId: 'command', serverId: null, channelId: 'dm', isDM: true,
    createdAt: new Date('2026-01-02T03:04:05Z') }
  assert.deepEqual(controlEnvelope(msg, null, 'model', 'next'), {
    type: 'inbound', eventKey: 'message:command', kind: 'model', messageId: 'command',
    scopeId: null, conversationId: 'dm', threadId: null, conversationKind: 'direct',
    userId: 'user', userDisplayName: 'User', content: 'next',
    occurredAt: '2026-01-02T03:04:05.000Z', groupId: null,
    repliedTo: null, mentions: [], attachments: [],
  })
})

test('rejection attribution fails closed when more than one send matches', () => {
  const one = [{ deliveryId: 'one', at: 100, serverId: 's', channelId: 'c' }]
  assert.equal(attributeRejection({ serverId: 's', channelId: 'c' }, one, 200), 'one')
  assert.equal(attributeRejection({ serverId: 's', channelId: 'post' }, [
    { ...one[0], threadId: 'post' }], 200), 'one')
  assert.equal(attributeRejection({ serverId: null, channelId: null }, [
    ...one, { deliveryId: 'two', at: 150, serverId: 's', channelId: 'c' }], 200), null)
  assert.equal(attributeRejection({ serverId: 's', channelId: 'c' }, one, 31_000), null)
})

test('large outbound text is split on unicode boundaries within the byte ceiling', () => {
  const chunks = splitForSend(`ab😀cd😀ef`, 6)
  assert.deepEqual(chunks, ['ab😀', 'cd😀', 'ef'])
  assert.ok(chunks.every((chunk) => Buffer.byteLength(chunk, 'utf8') <= 6))
  assert.deepEqual(splitForSend('abc', 1), ['a', 'b', 'c'])
  assert.throws(() => splitForSend('😀', 3), /cannot contain one Unicode character/)
})

test('a fatal startup closes even while the supervisor keeps its stdin pipe open', async () => {
  const child = spawn(process.execPath, ['bridge.mjs'], { cwd: import.meta.dirname,
    stdio: ['pipe', 'pipe', 'pipe'] })
  child.stdin.write('{"mode":"invalid"}\n')
  const timeout = setTimeout(() => child.kill('SIGKILL'), 2_000)
  const [code] = await once(child, 'exit')
  clearTimeout(timeout)
  assert.equal(code, 1)
})
