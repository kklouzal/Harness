import assert from 'node:assert/strict'
import test from 'node:test'
import {
  accountAuthenticationReady,
  applyChannelAuthentication,
  createChannelRequestId,
  decodeChannelAccounts,
  decodeChannelAuthentication,
  decodeChannelBindings,
  decodeChannelConversationRotation,
  decodeChannelPlugins,
  decodeChannelRuntime,
  decodeChannelVoiceSession,
  formatAllowedUsers,
  parseAllowedUsers,
  pluginSupportsInboundKind,
} from './channelManagement.ts'

const timestamp = '2026-08-30T12:00:00Z'

test('late channel authentication cannot undo a newer account edit', () => {
  const [account] = decodeChannelAccounts([{
    id: 'account', name: 'Community bot', type: 'discord', configuration: {},
    authenticationState: 'authenticated', authenticationDisplayName: 'Bot',
    voiceFollowTargetUserId: null,
    enabled: false, revision: 3, createdAt: timestamp, updatedAt: timestamp,
    bindingCount: 0,
  }])
  const authentication = {
    accountId: 'account', authenticated: true, state: 'authenticated' as const,
    displayName: 'Old bot', enabled: true, revision: 2,
  }
  assert.equal(applyChannelAuthentication(account, authentication), account)
  assert.equal(applyChannelAuthentication(account, { ...authentication, accountId: 'other', revision: 4 }), account)
  assert.equal(applyChannelAuthentication(account, { ...authentication, revision: 4 }), account)
  const refreshed = applyChannelAuthentication(account, { ...authentication, revision: 3 })
  assert.equal(refreshed.enabled, true)
  assert.equal(refreshed.revision, 3)
  assert.equal(refreshed.name, account.name)
})

test('channel descriptors retain provider-neutral fields and capability discovery', () => {
  const [plugin] = decodeChannelPlugins([{
    type: 'discord',
    displayName: 'Discord',
    capabilityNames: ['authentication', 'inboundText', 'inboundGroupMessages'],
    configurationFields: [
      { key: 'token', label: 'Bot token', kind: 'secret', required: true, helpText: null, minimum: null, maximum: null, maximumLength: 4096 },
    ],
    bindingPresentation: {
      helpText: 'Use Discord IDs, not names.',
      discoverTopology: false,
      displayName: { label: 'Harness display name', helpText: 'Local label.', placeholder: 'Support', required: true },
      allowedUsers: { label: 'Discord user IDs', helpText: 'One user ID per line.', placeholder: null, required: false },
      direct: null,
      group: {
        label: 'Server channel', helpText: 'One Discord server channel.',
        conversationId: { label: 'Channel ID', helpText: 'Discord channel ID.', placeholder: null, required: true },
        scopeId: { label: 'Server ID', helpText: 'Discord server ID.', placeholder: null, required: true },
        threadId: null,
        subconversations: { label: 'Forum', helpText: 'One conversation per post.' },
      },
    },
  }])
  assert.ok(plugin)
  assert.equal(pluginSupportsInboundKind(plugin, 'group'), true)
  assert.equal(pluginSupportsInboundKind(plugin, 'direct'), false)
  assert.equal(plugin.bindingPresentation?.group?.scopeId?.label, 'Server ID')
  assert.equal(plugin.bindingPresentation?.group?.subconversations?.label, 'Forum')
  assert.equal(plugin.bindingPresentation?.allowedUsers.required, false)
  assert.equal(plugin.bindingPresentation?.discoverTopology, false)
  for (const invalid of [false, 0, '', [], undefined])
    assert.throws(() => decodeChannelPlugins([{ ...plugin, bindingPresentation: {
      ...plugin.bindingPresentation, group: { ...plugin.bindingPresentation!.group, subconversations: invalid },
    } }]), /catalog is invalid/)
  assert.throws(() => decodeChannelPlugins([{ ...plugin, configurationFields: [
    { ...plugin.configurationFields[0], key: 'token\n' },
  ] }]), /catalog is invalid/)
})

test('accounts expose no credential material and enforce authentication readiness', () => {
  const [account] = decodeChannelAccounts([{
    id: 'account', name: 'Community bot', type: 'discord', configuration: {},
    authenticationState: 'unconfigured', authenticationDisplayName: null,
    voiceFollowTargetUserId: null,
    enabled: false, revision: 0, createdAt: timestamp, updatedAt: timestamp,
    bindingCount: 0,
  }])
  assert.ok(account)
  assert.deepEqual(account.configuration, {})
  assert.equal(account.voiceFollowTargetUserId, null)
  assert.equal(accountAuthenticationReady(account), false)
  assert.equal(accountAuthenticationReady({ ...account, authenticationState: 'authenticated' }), true)
  assert.equal(decodeChannelAccounts([{
    ...account, voiceFollowTargetUserId: 'cloak-user-id',
  }])[0]?.voiceFollowTargetUserId, 'cloak-user-id')
  assert.throws(() => decodeChannelAccounts([{ ...account, configuration: 'secret' }]))
  assert.throws(() => decodeChannelAccounts([{ ...account, voiceFollowTargetUserId: '' }]))
  assert.deepEqual(decodeChannelAuthentication({
    accountId: 'account', authenticated: true, state: 'authenticated',
    displayName: 'bot', enabled: true, revision: 2,
  }), {
    accountId: 'account', authenticated: true, state: 'authenticated',
    displayName: 'bot', enabled: true, revision: 2,
  })
})

test('runtime diagnostics distinguish unknown delivery from failures', () => {
  assert.deepEqual(decodeChannelRuntime({
    accountId: 'account', status: 'ready', botId: 'bot-id', botDisplayName: 'Bot',
    lastError: null, connectedAt: timestamp, updatedAt: timestamp,
    pendingInbound: 1, failedInbound: 2, queuedOutbound: 3,
    failedOutbound: 4, indeterminateOutbound: 5,
    pendingMaintenance: 6, failedMaintenance: 7,
  }), {
    accountId: 'account', status: 'ready', botId: 'bot-id', botDisplayName: 'Bot',
    lastError: null, connectedAt: timestamp, updatedAt: timestamp,
    pendingInbound: 1, failedInbound: 2, queuedOutbound: 3,
    failedOutbound: 4, indeterminateOutbound: 5,
    pendingMaintenance: 6, failedMaintenance: 7,
  })
  assert.throws(() => decodeChannelRuntime({
    accountId: 'account', status: 'delivered', botId: null, botDisplayName: null,
    lastError: null, connectedAt: null, updatedAt: null,
    pendingInbound: 0, failedInbound: 0, queuedOutbound: 0,
    failedOutbound: 0, indeterminateOutbound: 0,
    pendingMaintenance: 0, failedMaintenance: 0,
  }))
})

test('allowed users use exact opaque IDs, optional labels, and default deny', () => {
  assert.deepEqual(parseAllowedUsers(''), [])
  const users = parseAllowedUsers('123 | Alice\nopaque:user:456')
  assert.deepEqual(users, [
    { nativeUserId: '123', displayName: 'Alice', enabled: true },
    { nativeUserId: 'opaque:user:456', displayName: null, enabled: true },
  ])
  assert.equal(formatAllowedUsers([
    ...users.map((user, index) => ({
      ...user, id: String(index), createdAt: timestamp, updatedAt: timestamp,
    })),
    { id: 'disabled', nativeUserId: 'blocked', displayName: 'Blocked', enabled: false, createdAt: timestamp, updatedAt: timestamp },
  ]), '123 | Alice\nopaque:user:456')
  assert.throws(() => parseAllowedUsers('123\n123 | Renamed'), /repeated/)
})

test('bindings retain exact scope, conversation, thread, agent, and user routing', () => {
  const [binding] = decodeChannelBindings([{
    id: 'binding', accountId: 'account', accountName: 'Bot', channelType: 'discord',
    agentId: 'agent', agentName: 'Helper', conversationId: 'canonical',
    providerId: 'provider', providerName: 'Provider', selectedModel: 'model',
    reasoningEffort: 'high',
    displayName: 'support / triage', conversationKind: 'group', nativeScopeId: 'guild',
    nativeConversationId: 'channel', nativeThreadId: 'thread', routingMode: 'single',
    channelMode: 'text',
    showThinking: false, showTokenUsage: true,
    enabled: true,
    nativeAvailable: true, nativeAvailabilityReason: null, nativeObservedAt: timestamp,
    revision: 1, createdAt: timestamp, updatedAt: timestamp,
    allowedUsers: [{ id: 'allowed', nativeUserId: 'user', displayName: 'User', enabled: true, createdAt: timestamp, updatedAt: timestamp }],
  }])
  assert.ok(binding)
  assert.deepEqual(
    [binding.nativeScopeId, binding.nativeConversationId, binding.nativeThreadId,
      binding.agentId, binding.providerId, binding.selectedModel, binding.reasoningEffort,
      binding.showThinking, binding.showTokenUsage],
    ['guild', 'channel', 'thread', 'agent', 'provider', 'model', 'high', false, true],
  )
  assert.throws(() => decodeChannelBindings([{ ...binding, showThinking: 'yes' }]))
  assert.throws(() => decodeChannelBindings([{ ...binding, allowedUsers: [
    binding.allowedUsers[0], binding.allowedUsers[0],
  ] }]))
})

test('voice sessions expose media readiness without leaking transport details', () => {
  assert.deepEqual(decodeChannelVoiceSession({
    status: 'connected', scopeId: 'server', conversationId: 'voice',
    joinedAt: timestamp, participants: [{ nativeUserId: 'speaker', muted: false,
      deafened: false, serverMuted: false, serverDeafened: false,
      reconnecting: false }],
    mediaReady: true, mediaState: 'publishReady',
    canListen: false, canSpeak: true,
  }).participants[0]?.nativeUserId, 'speaker')
  assert.throws(() => decodeChannelVoiceSession({
    status: 'connected', scopeId: 'server', conversationId: 'voice',
    joinedAt: timestamp, participants: [], mediaReady: false,
    mediaState: 'publishReady', canListen: false, canSpeak: true,
  }))
})

test('conversation rotations retain the active and preserved conversation identities', () => {
  assert.deepEqual(decodeChannelConversationRotation({
    bindingId: 'binding',
    agentId: 'agent',
    previousConversationId: 'old-conversation',
    conversationId: 'new-conversation',
    bindingRevision: 4,
    replayed: false,
    createdAt: timestamp,
  }), {
    bindingId: 'binding',
    agentId: 'agent',
    previousConversationId: 'old-conversation',
    conversationId: 'new-conversation',
    bindingRevision: 4,
    replayed: false,
    createdAt: timestamp,
  })
  assert.throws(() => decodeChannelConversationRotation({
    bindingId: 'binding', conversationId: 'new-conversation',
  }))
})

test('channel mutation IDs remain available outside a secure browser context', () => {
  assert.equal(createChannelRequestId({
    crypto: { randomUUID: () => 'native-random-id' },
  }), 'native-random-id')
  const first = createChannelRequestId({ crypto: null, now: () => 1, random: () => 0.5 })
  const second = createChannelRequestId({ crypto: null, now: () => 1, random: () => 0.5 })
  assert.ok(first.startsWith('channel-conversation-'))
  assert.notEqual(first, second)
})

test('runtime diagnostics accept an empty stored bridge error but keep its length bound', () => {
  const runtime = {
    accountId: 'account', status: 'error', botId: null, botDisplayName: null,
    lastError: '', connectedAt: null, updatedAt: timestamp,
    pendingInbound: 0, failedInbound: 0, queuedOutbound: 0,
    failedOutbound: 0, indeterminateOutbound: 0, pendingMaintenance: 0, failedMaintenance: 0,
  }
  assert.equal(decodeChannelRuntime(runtime).lastError, '')
  assert.throws(() => decodeChannelRuntime({ ...runtime, lastError: 'x'.repeat(1_001) }))
})
