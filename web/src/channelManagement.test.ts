import assert from 'node:assert/strict'
import test from 'node:test'
import {
  audienceThresholdFromPercent,
  audienceThresholdPercent,
  accountAuthenticationReady,
  applyChannelAuthentication,
  bindingDisabledTools,
  bindingChannelNameStale,
  bindingPlaceText,
  channelNameLookupFor,
  decodeBindingChannelName,
  bindingToolsSummary,
  bindingVoiceJoined,
  bindingVoiceSummary,
  decodeBindingToolCatalog,
  decodeChannelAccounts,
  decodeChannelAuthentication,
  decodeChannelBindings,
  normalizeVoiceStopPhrases,
  voiceStopTokens,
  decodeChannelConversationRotation,
  decodeChannelPlugins,
  decodeChannelProjects,
  decodeChannelRuntime,
  decodeChannelVoiceSession,
  formatAllowedUsers,
  groupBindingTools,
  parseAllowedUsers,
  pluginSupportsInboundKind,
  projectBindingDefaults,
  channelFailureSummary, decodeChannelFailures,
} from './channelManagement.ts'

const timestamp = '2026-08-30T12:00:00Z'

test('late channel authentication cannot undo a newer account edit', () => {
  const [account] = decodeChannelAccounts([{
    id: 'account', name: 'Community bot', type: 'cloak', configuration: {},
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
    type: 'cloak',
    displayName: 'Cloak',
    capabilityNames: ['authentication', 'inboundText', 'inboundGroupMessages'],
    configurationFields: [
      { key: 'token', label: 'Bot token', kind: 'secret', required: true, helpText: null, minimum: null, maximum: null, maximumLength: 4096 },
    ],
    bindingPresentation: {
      helpText: 'Use Cloak IDs, not names.',
      discoverTopology: false,
      displayName: { label: 'Harness display name', helpText: 'Local label.', placeholder: 'Support', required: true },
      allowedUsers: { label: 'Cloak user IDs', helpText: 'One user ID per line.', placeholder: null, required: false },
      direct: null,
      group: {
        label: 'Server channel', helpText: 'One Cloak server channel.',
        conversationId: { label: 'Channel ID', helpText: 'Cloak channel ID.', placeholder: null, required: true },
        scopeId: { label: 'Server ID', helpText: 'Cloak server ID.', placeholder: null, required: true },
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
    id: 'account', name: 'Community bot', type: 'cloak', configuration: {},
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
    id: 'binding', accountId: 'account', accountName: 'Bot', channelType: 'cloak',
    agentId: 'agent', agentName: 'Helper', conversationId: 'canonical',
    providerId: 'provider', providerName: 'Provider', selectedModel: 'model',
    reasoningEffort: 'high',
    displayName: 'support / triage', conversationKind: 'group', nativeScopeId: 'guild',
    nativeConversationId: 'channel', nativeThreadId: 'thread', routingMode: 'single',
    channelMode: 'text', requireAgentName: false, multiUser: false, voiceCoalescing: false, voiceStopPhrases: [], nodeRestricted: true,
    showThinking: false, showTokenUsage: true,
    projectId: null, projectName: null, attachDiff: false,
    enabled: true,
    nativeAvailable: true, nativeAvailabilityReason: null, nativeObservedAt: timestamp, disabledTools: [], activeMemory: false, activeMemorySummarize: 'agent', allowMemoryLookups: false, audienceThreshold: null,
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
  assert.equal(binding.requireAgentName, false)
  assert.equal(decodeChannelBindings([{ ...binding, channelMode: 'voice', requireAgentName: true }])[0]?.requireAgentName, true)
  for (const invalid of [undefined, null, 0, 1, 'false', 'true'])
    assert.throws(() => decodeChannelBindings([{ ...binding, requireAgentName: invalid }]), /bindings response is invalid/)
  assert.throws(() => decodeChannelBindings([{ ...binding, allowedUsers: [
    binding.allowedUsers[0], binding.allowedUsers[0],
  ] }]))
  // The stored channel name comes with the time it was read, or neither is known.
  assert.deepEqual([binding.nativeConversationName, binding.nativeConversationNameObservedAt], [null, null])
  const named = decodeChannelBindings([{ ...binding, nativeConversationName: 'general', nativeConversationNameObservedAt: timestamp }])[0]
  assert.deepEqual([named?.nativeConversationName, named?.nativeConversationNameObservedAt], ['general', timestamp])
  for (const invalid of [{ nativeConversationName: 'general', nativeConversationNameObservedAt: null },
    { nativeConversationName: null, nativeConversationNameObservedAt: timestamp }, { nativeConversationName: '', nativeConversationNameObservedAt: timestamp }])
    assert.throws(() => decodeChannelBindings([{ ...binding, ...invalid }]), /bindings response is invalid/)
})

test('multi-user bindings are group bindings with a strict boolean flag', () => {
  const base = {
    id: 'binding', accountId: 'account', accountName: 'Bot', channelType: 'cloak',
    agentId: 'agent', agentName: 'Helper', conversationId: 'canonical',
    providerId: 'provider', providerName: 'Provider', selectedModel: 'model', reasoningEffort: null,
    displayName: 'team room', conversationKind: 'group', nativeScopeId: 'server',
    nativeConversationId: 'channel', nativeThreadId: null, routingMode: 'single',
    channelMode: 'text', requireAgentName: false, multiUser: true, voiceCoalescing: false, voiceStopPhrases: [], nodeRestricted: true, showThinking: true, showTokenUsage: true,
    projectId: null, projectName: null, attachDiff: false,
    enabled: true, nativeAvailable: true, nativeAvailabilityReason: null, nativeObservedAt: null, disabledTools: [], activeMemory: false, activeMemorySummarize: 'agent', allowMemoryLookups: false, audienceThreshold: null,
    revision: 0, createdAt: timestamp, updatedAt: timestamp, allowedUsers: [],
  }
  assert.equal(decodeChannelBindings([base])[0]?.multiUser, true)
  assert.equal(decodeChannelBindings([{ ...base, channelMode: 'voice' }])[0]?.multiUser, true)
  assert.equal(decodeChannelBindings([{ ...base, multiUser: false }])[0]?.multiUser, false)
  assert.equal(decodeChannelBindings([{ ...base, conversationKind: 'direct', nativeScopeId: null, multiUser: false }])[0]?.multiUser, false)
  assert.throws(() => decodeChannelBindings([{ ...base, conversationKind: 'direct', nativeScopeId: null }]), /bindings response is invalid/)
  for (const invalid of [undefined, null, 0, 1, 'false', 'true'])
    assert.throws(() => decodeChannelBindings([{ ...base, multiUser: invalid }]), /bindings response is invalid/)
})

test('memory lookups are a strict boolean flag that only a multi-user binding can have', () => {
  const base = {
    id: 'binding', accountId: 'account', accountName: 'Bot', channelType: 'cloak',
    agentId: 'agent', agentName: 'Helper', conversationId: 'canonical',
    providerId: 'provider', providerName: 'Provider', selectedModel: 'model', reasoningEffort: null,
    displayName: 'team room', conversationKind: 'group', nativeScopeId: 'server',
    nativeConversationId: 'channel', nativeThreadId: null, routingMode: 'single',
    channelMode: 'text', requireAgentName: false, multiUser: true, voiceCoalescing: false, voiceStopPhrases: [], nodeRestricted: true, showThinking: true, showTokenUsage: true,
    projectId: null, projectName: null, attachDiff: false,
    enabled: true, nativeAvailable: true, nativeAvailabilityReason: null, nativeObservedAt: null, disabledTools: [], activeMemory: false, activeMemorySummarize: 'agent', allowMemoryLookups: true, audienceThreshold: null,
    revision: 0, createdAt: timestamp, updatedAt: timestamp, allowedUsers: [],
  }
  assert.equal(decodeChannelBindings([base])[0]?.allowMemoryLookups, true)
  assert.equal(decodeChannelBindings([{ ...base, allowMemoryLookups: false }])[0]?.allowMemoryLookups, false)
  assert.equal(decodeChannelBindings([{ ...base, multiUser: false, allowMemoryLookups: false }])[0]?.allowMemoryLookups, false)
  assert.throws(() => decodeChannelBindings([{ ...base, multiUser: false }]), /bindings response is invalid/)
  for (const invalid of [undefined, null, 0, 1, 'false', 'true'])
    assert.throws(() => decodeChannelBindings([{ ...base, allowMemoryLookups: invalid }]), /bindings response is invalid/)
})

test('the Audience threshold is null or a fraction in (0, 1] of a multi-user binding', () => {
  const base = {
    id: 'binding', accountId: 'account', accountName: 'Bot', channelType: 'cloak',
    agentId: 'agent', agentName: 'Helper', conversationId: 'canonical',
    providerId: 'provider', providerName: 'Provider', selectedModel: 'model', reasoningEffort: null,
    displayName: 'team room', conversationKind: 'group', nativeScopeId: 'server',
    nativeConversationId: 'channel', nativeThreadId: null, routingMode: 'single',
    channelMode: 'text', requireAgentName: true, multiUser: true, voiceCoalescing: false, voiceStopPhrases: [], nodeRestricted: true, showThinking: true, showTokenUsage: true,
    projectId: null, projectName: null, attachDiff: false,
    enabled: true, nativeAvailable: true, nativeAvailabilityReason: null, nativeObservedAt: null, disabledTools: [], activeMemory: false, activeMemorySummarize: 'agent', allowMemoryLookups: false, audienceThreshold: null,
    revision: 0, createdAt: timestamp, updatedAt: timestamp, allowedUsers: [],
  }
  for (const valid of [null, 0.98, 1, 0.001])
    assert.equal(decodeChannelBindings([{ ...base, audienceThreshold: valid }])[0]?.audienceThreshold, valid)
  for (const invalid of [undefined, 0, -0.5, 1.5, '0.9', Number.NaN, Number.POSITIVE_INFINITY, true])
    assert.throws(() => decodeChannelBindings([{ ...base, audienceThreshold: invalid }]), /bindings response is invalid/)
  assert.throws(() => decodeChannelBindings([{ ...base, multiUser: false, audienceThreshold: 0.98 }]), /bindings response is invalid/)
  assert.equal(decodeChannelBindings([{ ...base, multiUser: false }])[0]?.audienceThreshold, null)
})

test('an Audience threshold percentage converts to the fraction the API takes and back', () => {
  assert.deepEqual(audienceThresholdFromPercent('98'), { value: 0.98, error: null })
  assert.deepEqual(audienceThresholdFromPercent(' 100 '), { value: 1, error: null })
  assert.deepEqual(audienceThresholdFromPercent('92.5'), { value: 0.925, error: null })
  assert.deepEqual(audienceThresholdFromPercent('0.1'), { value: 0.001, error: null })
  for (const invalid of ['', '0', '0.05', '100.1', '-5', 'abc', '1e2'])
    assert.match(audienceThresholdFromPercent(invalid).error ?? '', /percentage from 0.1 to 100/)
  assert.equal(audienceThresholdPercent(0.98), '98')
  assert.equal(audienceThresholdPercent(0.925), '92.5')
  assert.equal(audienceThresholdPercent(1), '100')
})

test('voice coalescing is a strict boolean flag of voice bindings', () => {
  const base = {
    id: 'binding', accountId: 'account', accountName: 'Bot', channelType: 'cloak',
    agentId: 'agent', agentName: 'Helper', conversationId: 'canonical',
    providerId: 'provider', providerName: 'Provider', selectedModel: 'model', reasoningEffort: null,
    displayName: 'voice room', conversationKind: 'group', nativeScopeId: 'server',
    nativeConversationId: 'voice', nativeThreadId: null, routingMode: 'single',
    channelMode: 'voice', requireAgentName: false, multiUser: false, voiceCoalescing: true, voiceStopPhrases: ['stop'], nodeRestricted: true, showThinking: true, showTokenUsage: true,
    projectId: null, projectName: null, attachDiff: false,
    enabled: true, nativeAvailable: true, nativeAvailabilityReason: null, nativeObservedAt: null, disabledTools: [], activeMemory: false, activeMemorySummarize: 'agent', allowMemoryLookups: false, audienceThreshold: null,
    revision: 0, createdAt: timestamp, updatedAt: timestamp, allowedUsers: [],
  }
  assert.equal(decodeChannelBindings([base])[0]?.voiceCoalescing, true)
  assert.equal(decodeChannelBindings([base])[0]?.suspendedReason, null)
  assert.equal(decodeChannelBindings([{ ...base, enabled: false, suspendedReason: 'owner_ineligible' }])[0]?.suspendedReason, 'owner_ineligible')
  assert.throws(() => decodeChannelBindings([{ ...base, suspendedReason: 'because' }]))
  assert.equal(decodeChannelBindings([{ ...base, voiceCoalescing: false }])[0]?.voiceCoalescing, false)
  assert.equal(decodeChannelBindings([{ ...base, channelMode: 'text', voiceCoalescing: false }])[0]?.voiceCoalescing, false)
  assert.throws(() => decodeChannelBindings([{ ...base, channelMode: 'text' }]), /bindings response is invalid/)
  for (const invalid of [undefined, null, 0, 1, 'false', 'true'])
    assert.throws(() => decodeChannelBindings([{ ...base, voiceCoalescing: invalid }]), /bindings response is invalid/)
})

test('voice stop words are normalized, de-duplicated in order and refused with the server\'s messages', () => {
  assert.deepEqual(normalizeVoiceStopPhrases(['  Be   QUIET ', 'Cancel', 'be quiet', 'STOP'], 'Claudia'), ['be quiet', 'cancel', 'stop'])
  assert.deepEqual(normalizeVoiceStopPhrases(['Don\u2019t', 'Zoe\u0308'], 'Claudia'), ["don't", 'zo\u00eb'])
  assert.deepEqual(voiceStopTokens("…Nova — stop it'"), ['nova', 'stop', 'it'])
  assert.equal(normalizeVoiceStopPhrases(Array.from({ length: 16 }, (_, index) => `word${index}`), 'Claudia').length, 16)
  assert.deepEqual(normalizeVoiceStopPhrases(['abcdefghi abcdefghi abcdefghi abcdefghij'], 'Claudia'), ['abcdefghi abcdefghi abcdefghi abcdefghij'])
  const refused: [string[], string][] = [
    [[], 'A voice binding needs at least one stop word.'],
    [Array.from({ length: 17 }, (_, index) => `word${index}`), 'At most 16 stop words can be set.'],
    [['stop', ''], 'Stop word 2 is empty.'],
    [['   '], 'Stop word 1 is empty.'],
    [["'"], 'Stop word 1 is empty.'],
    [['stop!'], 'Stop word 1 may contain only letters, digits, apostrophes and spaces.'],
    [['stop-now'], 'Stop word 1 may contain only letters, digits, apostrophes and spaces.'],
    [['one two three four five'], 'Stop word 1 must be at most 4 words.'],
    [['abcdefghij abcdefghij abcdefghij abcdefghij'], 'Stop word 1 must be at most 40 characters.'],
    [['please'], 'Stop word 1 needs a word other than hey, ok, okay, please, it, that, now, talking and playing.'],
    [['cancel', 'hey now'], 'Stop word 2 needs a word other than hey, ok, okay, please, it, that, now, talking and playing.'],
    [['cancel', 'Claudia stop', 'claudia'], 'Stop word 2 must not contain the agent\u2019s name.'],
    // Every entry's own checks come first, as on the server.
    [['claudia stop', 'stop!'], 'Stop word 2 may contain only letters, digits, apostrophes and spaces.'],
  ]
  for (const [entries, message] of refused)
    assert.throws(() => normalizeVoiceStopPhrases(entries, 'Claudia'), { message })
  assert.throws(() => normalizeVoiceStopPhrases(['claudia voice'], 'Claudia Voice'), { message: 'Stop word 1 must not contain the agent\u2019s name.' })
  assert.deepEqual(normalizeVoiceStopPhrases(['claudia'], 'Claudia Voice'), ['claudia'])
  // Whitespace is .NET's: U+0085 separates and is trimmed, U+FEFF is neither.
  assert.deepEqual(normalizeVoiceStopPhrases(['\u0085be\u0085quiet\u0085'], 'Claudia'), ['be quiet'])
  assert.throws(() => normalizeVoiceStopPhrases(['\u0085'], 'Claudia'), { message: 'Stop word 1 is empty.' })
  for (const entry of ['\ufeff', '\ufeffstop', 'be\ufeffquiet'])
    assert.throws(() => normalizeVoiceStopPhrases([entry], 'Claudia'), { message: 'Stop word 1 may contain only letters, digits, apostrophes and spaces.' })
  assert.deepEqual(normalizeVoiceStopPhrases(['claudias stop'], 'Claudia'), ['claudias stop'])
})

test('bindings carry their voice stop words as a bounded list of strings', () => {
  const base = {
    id: 'binding', accountId: 'account', accountName: 'Bot', channelType: 'cloak', agentId: 'agent', agentName: 'Helper', conversationId: 'canonical',
    providerId: 'provider', providerName: 'Provider', selectedModel: 'model', reasoningEffort: null, displayName: 'voice room', conversationKind: 'group',
    nativeScopeId: 'server', nativeConversationId: 'voice', nativeThreadId: null, routingMode: 'single', channelMode: 'voice', requireAgentName: false,
    multiUser: false, voiceCoalescing: true, voiceStopPhrases: ['cancel', 'be quiet'], nodeRestricted: true, showThinking: true, showTokenUsage: true,
    projectId: null, projectName: null, attachDiff: false, enabled: true, nativeAvailable: true, nativeAvailabilityReason: null, nativeObservedAt: null,
    revision: 0, createdAt: timestamp, updatedAt: timestamp, allowedUsers: [], disabledTools: [], activeMemory: false, activeMemorySummarize: 'agent',
    allowMemoryLookups: false,
    audienceThreshold: null,
  }
  assert.deepEqual(decodeChannelBindings([base])[0]?.voiceStopPhrases, ['cancel', 'be quiet'])
  for (const invalid of [undefined, null, 'stop', [1], [''], ['x'.repeat(41)], Array.from({ length: 17 }, () => 'stop')])
    assert.throws(() => decodeChannelBindings([{ ...base, voiceStopPhrases: invalid }]), /bindings response is invalid/)
})

test('coding bindings carry their project and diff setting consistently', () => {
  const base = {
    id: 'binding', accountId: 'account', accountName: 'Bot', channelType: 'cloak',
    agentId: 'agent', agentName: 'Coder', conversationId: 'template',
    providerId: 'provider', providerName: 'Provider', selectedModel: 'model', reasoningEffort: null,
    displayName: 'builds', conversationKind: 'group', nativeScopeId: 'server',
    nativeConversationId: 'forum', nativeThreadId: null, routingMode: 'subconversation',
    channelMode: 'text', requireAgentName: false, multiUser: false, voiceCoalescing: false, voiceStopPhrases: [], nodeRestricted: true, showThinking: true, showTokenUsage: true,
    projectId: 'project', projectName: 'Parser', attachDiff: true,
    enabled: true, nativeAvailable: true, nativeAvailabilityReason: null, nativeObservedAt: null, disabledTools: [], activeMemory: false, activeMemorySummarize: 'agent', allowMemoryLookups: false, audienceThreshold: null,
    revision: 0, createdAt: timestamp, updatedAt: timestamp, allowedUsers: [],
  }
  const [binding] = decodeChannelBindings([base])
  assert.deepEqual([binding?.projectId, binding?.projectName, binding?.attachDiff], ['project', 'Parser', true])
  for (const invalid of [
    { projectName: null }, { projectId: null }, { projectId: null, projectName: null },
    { attachDiff: 'true' }, { attachDiff: undefined }, { projectId: undefined },
  ])
    assert.throws(() => decodeChannelBindings([{ ...base, ...invalid }]), /bindings response is invalid/)
  assert.equal(decodeChannelBindings([{ ...base, projectId: null, projectName: null, attachDiff: false }])[0]?.projectId, null)
})

test('projects pre-fill a coding binding with the pinned agent and model only when they still exist', () => {
  const [ready, creating] = decodeChannelProjects([
    { id: 'p1', name: 'Parser', state: 'ready', defaultAgentId: 'coder', defaultProviderId: 'local', defaultModel: 'qwen' },
    { id: 'p2', name: 'Draft', state: 'creating', defaultAgentId: null, defaultProviderId: null, defaultModel: null },
  ])
  assert.ok(ready && creating)
  assert.equal(ready.ready, true)
  assert.equal(creating.ready, false)
  assert.deepEqual(projectBindingDefaults(ready, ['coder'], [{ id: 'local', model: 'base' }]),
    { agentId: 'coder', providerId: 'local', model: 'qwen', reasoningEffort: null })
  assert.deepEqual(projectBindingDefaults({ ...ready, defaultModel: null }, ['coder'], [{ id: 'local', model: 'base' }]),
    { agentId: 'coder', providerId: 'local', model: 'base', reasoningEffort: null })
  assert.deepEqual(projectBindingDefaults(ready, ['other'], []), {})
  assert.throws(() => decodeChannelProjects([{ id: 'p', name: 'x', state: 'gone', defaultAgentId: null, defaultProviderId: null, defaultModel: null }]))
  assert.throws(() => decodeChannelProjects({}))
})

test('voice sessions expose media readiness without leaking transport details', () => {
  assert.deepEqual(decodeChannelVoiceSession({
    status: 'connected', scopeId: 'server', conversationId: 'voice',
    joinedAt: timestamp, participants: [{ nativeUserId: 'speaker', muted: false,
      deafened: false, serverMuted: false, serverDeafened: false,
      reconnecting: false }],
    mediaReady: true, mediaState: 'publishReady',
    canListen: false, canSpeak: true, movedFromAnotherAdministrator: false,
  }).participants[0]?.nativeUserId, 'speaker')
  assert.throws(() => decodeChannelVoiceSession({
    status: 'connected', scopeId: 'server', conversationId: 'voice',
    joinedAt: timestamp, participants: [], mediaReady: false,
    mediaState: 'publishReady', canListen: false, canSpeak: true, movedFromAnotherAdministrator: false,
  }))
})

test('a voice binding shows another Administrator\'s room only as in use there', () => {
  const binding = { nativeScopeId: 'server', nativeConversationId: 'voice' }
  const absent = { scopeId: null, conversationId: null, joinedAt: null, participants: [], mediaReady: false,
    mediaState: 'disconnected', canListen: false, canSpeak: false, movedFromAnotherAdministrator: false }
  const elsewhere = decodeChannelVoiceSession({ ...absent, status: 'otherAdministrator' })
  assert.equal(elsewhere.status, 'otherAdministrator')
  assert.equal(bindingVoiceJoined(elsewhere, binding), false)
  assert.equal(bindingVoiceSummary(elsewhere, binding), 'in use in another Administrator’s room')
  assert.equal(bindingVoiceSummary(decodeChannelVoiceSession({ ...absent, status: 'disconnected' }), binding), 'not joined')
  // It never names the room or carries its roster.
  for (const leak of [{ scopeId: 'server' }, { conversationId: 'their-room' }, { joinedAt: timestamp },
    { participants: [{ nativeUserId: 'theirs', muted: false, deafened: false, serverMuted: false, serverDeafened: false, reconnecting: false }] }])
    assert.throws(() => decodeChannelVoiceSession({ ...absent, status: 'otherAdministrator', ...leak }))
  assert.throws(() => decodeChannelVoiceSession({ ...absent, status: 'otherAdministrator', movedFromAnotherAdministrator: undefined }))

  const joined = decodeChannelVoiceSession({ ...absent, status: 'connected', scopeId: 'server', conversationId: 'voice',
    joinedAt: timestamp, mediaReady: true, mediaState: 'duplexReady', canListen: true, canSpeak: true,
    movedFromAnotherAdministrator: true })
  assert.equal(joined.movedFromAnotherAdministrator, true)
  assert.equal(bindingVoiceJoined(joined, binding), true)
  assert.equal(bindingVoiceSummary(joined, binding), 'joined · 0 participants · duplex media ready')
  assert.equal(bindingVoiceJoined(joined, { ...binding, nativeConversationId: 'moved' }), false)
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

test('bindings carry the tools switched off for them, as strings', () => {
  const [binding] = decodeChannelBindings([{
    id: 'binding', accountId: 'account', accountName: 'Bot', channelType: 'cloak', agentId: 'agent', agentName: 'Helper', conversationId: 'canonical',
    providerId: 'provider', providerName: 'Provider', selectedModel: 'model', reasoningEffort: null, displayName: 'room', conversationKind: 'group',
    nativeScopeId: 'server', nativeConversationId: 'channel', nativeThreadId: null, routingMode: 'single', channelMode: 'text', requireAgentName: false,
    multiUser: false, voiceCoalescing: false, voiceStopPhrases: [], nodeRestricted: true, showThinking: true, showTokenUsage: true, projectId: null, projectName: null,
    attachDiff: false, enabled: true, nativeAvailable: true, nativeAvailabilityReason: null, nativeObservedAt: null, revision: 0,
    createdAt: '2026-11-06T00:00:00Z', updatedAt: '2026-11-06T00:00:00Z', allowedUsers: [], disabledTools: ['exec', 'ssh'], activeMemory: false, activeMemorySummarize: 'agent', allowMemoryLookups: false, audienceThreshold: null,
  }])
  assert.ok(binding)
  assert.deepEqual(binding.disabledTools, ['exec', 'ssh'])
  for (const invalid of [undefined, null, 'exec', [1], ['']])
    assert.throws(() => decodeChannelBindings([{ ...binding, disabledTools: invalid }]), /bindings response is invalid/)
})

test('bindings carry active memory, which is never on for a multi-user binding or one without memory_search', () => {
  const [binding] = decodeChannelBindings([{
    id: 'binding', accountId: 'account', accountName: 'Bot', channelType: 'cloak', agentId: 'agent', agentName: 'Helper', conversationId: 'canonical',
    providerId: 'provider', providerName: 'Provider', selectedModel: 'model', reasoningEffort: null, displayName: 'room', conversationKind: 'group',
    nativeScopeId: 'server', nativeConversationId: 'channel', nativeThreadId: null, routingMode: 'single', channelMode: 'text', requireAgentName: false,
    multiUser: false, voiceCoalescing: false, voiceStopPhrases: [], nodeRestricted: true, showThinking: true, showTokenUsage: true, projectId: null, projectName: null,
    attachDiff: false, enabled: true, nativeAvailable: true, nativeAvailabilityReason: null, nativeObservedAt: null, revision: 0,
    createdAt: '2026-11-06T00:00:00Z', updatedAt: '2026-11-06T00:00:00Z', allowedUsers: [], disabledTools: [], activeMemory: true, activeMemorySummarize: 'off', allowMemoryLookups: false, audienceThreshold: null,
  }])
  assert.ok(binding)
  assert.deepEqual([binding.activeMemory, binding.activeMemorySummarize], [true, 'off'])
  for (const summarize of ['agent', 'on', 'off'])
    assert.equal(decodeChannelBindings([{ ...binding, activeMemorySummarize: summarize }])[0]?.activeMemorySummarize, summarize)
  for (const invalid of [undefined, null, 'true', 1])
    assert.throws(() => decodeChannelBindings([{ ...binding, activeMemory: invalid }]), /bindings response is invalid/)
  for (const invalid of [undefined, null, '', 'default', true])
    assert.throws(() => decodeChannelBindings([{ ...binding, activeMemorySummarize: invalid }]), /bindings response is invalid/)
  assert.throws(() => decodeChannelBindings([{ ...binding, multiUser: true }]), /bindings response is invalid/)
  assert.throws(() => decodeChannelBindings([{ ...binding, disabledTools: ['memory_search'] }]), /bindings response is invalid/)
  assert.equal(decodeChannelBindings([{ ...binding, multiUser: true, activeMemory: false }])[0]?.multiUser, true)
  assert.equal(decodeChannelBindings([{ ...binding, multiUser: true, allowMemoryLookups: true }])[0]?.activeMemory, true)
  assert.equal(decodeChannelBindings([{ ...binding, disabledTools: ['memory_search'], activeMemory: false }])[0]?.activeMemory, false)
})

test('the binding tool catalog is strict, grouped in server order, and counts what is on', () => {
  const tools = decodeBindingToolCatalog({ tools: [
    { name: 'exec', group: 'Commands', label: 'Run commands' },
    { name: 'web_search', group: 'Web', label: 'Web search' },
    { name: 'exec_status', group: 'Commands', label: 'Background job status' },
    { name: 'ssh', group: 'Devices', label: 'SSH hosts' },
  ] })
  assert.deepEqual(groupBindingTools(tools).map(({ group, tools: members }) => [group, members.map((tool) => tool.name)]),
    [['Commands', ['exec', 'exec_status']], ['Web', ['web_search']], ['Devices', ['ssh']]])
  for (const invalid of [null, {}, { tools: null }, { tools: [{ name: 'exec', group: 'Commands' }] },
    { tools: [{ name: 'exec', group: 'Commands', label: 'a' }, { name: 'exec', group: 'Web', label: 'b' }] }])
    assert.throws(() => decodeBindingToolCatalog(invalid), /tool list is invalid/)
  // A save sends only names the catalog knows, in its order; an unknown stored name is dropped.
  assert.deepEqual(bindingDisabledTools(['ssh', 'retired_tool', 'exec'], tools), ['exec', 'ssh'])
  assert.equal(bindingToolsSummary([], tools), '4 of 4 tools on')
  assert.equal(bindingToolsSummary(['ssh', 'retired_tool'], tools), '3 of 4 tools on')
  assert.equal(bindingToolsSummary([], null), 'all on')
  assert.equal(bindingToolsSummary(['ssh'], null), '1 switched off')
})

test('channel failures decode without message text and are described in words', () => {
  const at = '2026-11-08T12:00:00Z'
  const { failures, limit, total } = decodeChannelFailures({ limit: 50, total: 7, failures: [
    { id: 'a', direction: 'inbound', status: 'failed', reason: 'attachment_unavailable', detail: null, at, bindingName: 'Team / #general' },
    { id: 'b', direction: 'outbound', status: 'indeterminate', reason: null, detail: 'timeout', at, bindingName: null },
    { id: 'c', direction: 'outbound', status: 'rejected', reason: null, detail: '', at, bindingName: null },
    { id: 'd', direction: 'outbound', status: 'failed', reason: null, detail: null, at, bindingName: null }] })
  assert.equal(limit, 50)
  assert.equal(total, 7)
  assert.deepEqual(failures.map(channelFailureSummary), ['A message could not be processed (attachment unavailable)',
    'A reply may not have been delivered (no confirmation)', 'A reply was refused by the channel', 'A reply could not be sent'])
  assert.equal(failures[2]!.detail, null)
  for (const invalid of [null, { failures: [] }, { limit: 50, total: 0, failures: [{ id: 'a', direction: 'inbound', status: 'failed', reason: null, detail: null, at, bindingName: null }] }, { limit: 50, total: 1, failures: [{ id: 'a', direction: 'sideways', status: 'failed', reason: null, detail: null, at, bindingName: null }] },
    { limit: 50, total: 1, failures: [{ id: 'a', direction: 'inbound', status: 'failed', reason: null, detail: null, at: 'never', bindingName: null }] }])
    assert.throws(() => decodeChannelFailures(invalid), /invalid/)
})

test('a binding detail names its place without Cloak IDs', () => {
  const group = { displayName: 'Build room', conversationKind: 'group' as const, nativeScopeId: '1234567890', nativeThreadId: null,
    nativeConversationName: null }
  assert.equal(bindingPlaceText(group), '“Build room” in Harness; Cloak does not send the server and channel names here (Edit shows the IDs)')
  assert.match(bindingPlaceText({ ...group, nativeThreadId: '9876543210' }), /server, channel and thread names/)
  assert.match(bindingPlaceText({ ...group, conversationKind: 'direct' }), /direct-message channel’s name/)
  for (const text of [bindingPlaceText(group), bindingPlaceText({ ...group, nativeThreadId: '9876543210' })]) assert.doesNotMatch(text, /\d{4,}/)
})

test('a binding detail shows Cloak’s channel name, and says why when it is not current', () => {
  const named = { displayName: 'Build room', conversationKind: 'group' as const, nativeScopeId: '1234567890', nativeThreadId: null,
    nativeConversationName: 'general' }
  const observedAt = '2026-11-11T10:00:00.000Z'
  // A stored name the page did not need to read again, and the answer of a read.
  assert.equal(bindingPlaceText(named), '#general (Cloak does not send the server’s name)')
  assert.equal(bindingPlaceText({ ...named, nativeConversationName: null }, { name: 'lounge', observedAt, state: 'current' }),
    '#lounge (Cloak does not send the server’s name)')
  assert.equal(bindingPlaceText({ ...named, nativeThreadId: '9876543210' }), 'a thread in #general (Cloak does not send the server’s name)')
  // Offline: the words, with the last known name when there is one.
  assert.equal(bindingPlaceText(named, { name: 'general', observedAt, state: 'offline' }),
    'Channel name not available while the Cloak account is offline; last known: #general')
  assert.equal(bindingPlaceText({ ...named, nativeConversationName: null }, { name: null, observedAt: null, state: 'offline' }),
    'Channel name not available while the Cloak account is offline')
  assert.equal(bindingPlaceText(named, { name: 'general', observedAt, state: 'unlisted' }),
    'Cloak does not list this channel for the bot; last known: #general')
  assert.equal(bindingPlaceText(named, 'checking'), '#general (checking Cloak for a newer name…)')
  assert.equal(bindingPlaceText({ ...named, nativeConversationName: null }, 'checking'), 'Reading the channel name from Cloak…')
  assert.equal(bindingPlaceText(named, 'failed'), 'The channel name could not be read; last known: #general')
  // No directory for this adapter: the binding's Harness name, as before.
  assert.match(bindingPlaceText({ ...named, nativeConversationName: null }, { name: null, observedAt: null, state: 'none' }), /“Build room” in Harness/)
  for (const lookup of [null, 'checking', 'failed', { name: 'general', observedAt, state: 'offline' }] as const)
    assert.doesNotMatch(bindingPlaceText(named, lookup), /\d{4,}/)
})

test('a binding’s channel name is read only when it is missing or an hour old, and a later save replaces the read', () => {
  const now = Date.parse('2026-11-11T12:00:00.000Z')
  const binding = { id: 'b', conversationKind: 'group' as const, nativeScopeId: 'server', nativeConversationNameObservedAt: null as string | null }
  assert.equal(bindingChannelNameStale(binding, now), true)
  assert.equal(bindingChannelNameStale({ ...binding, nativeConversationNameObservedAt: '2026-11-11T11:30:00.000Z' }, now), false)
  assert.equal(bindingChannelNameStale({ ...binding, nativeConversationNameObservedAt: '2026-11-11T11:00:00.000Z' }, now), true)
  assert.equal(bindingChannelNameStale({ ...binding, conversationKind: 'direct' }, now), false)
  assert.equal(bindingChannelNameStale({ ...binding, nativeScopeId: null }, now), false)
  const read = { bindingId: 'b', lookup: { name: 'general', observedAt: '2026-11-11T11:30:00.000Z', state: 'current' as const } }
  assert.equal(channelNameLookupFor({ id: 'b', nativeConversationNameObservedAt: '2026-11-11T11:30:00.000Z' }, read), read.lookup)
  assert.equal(channelNameLookupFor({ id: 'b', nativeConversationNameObservedAt: '2026-11-11T11:45:00.000Z' }, read), null)
  assert.equal(channelNameLookupFor({ id: 'other', nativeConversationNameObservedAt: null }, read), null)
  assert.equal(channelNameLookupFor({ id: 'b', nativeConversationNameObservedAt: null }, { bindingId: 'b', lookup: 'checking' }), 'checking')
  assert.deepEqual(decodeBindingChannelName({ name: 'general', observedAt: '2026-11-11T11:30:00.000Z', state: 'current' }), read.lookup)
  for (const invalid of [null, { name: 'general', observedAt: null, state: 'current' }, { name: null, observedAt: null, state: 'stale' },
    { name: '', observedAt: '2026-11-11T11:30:00.000Z', state: 'current' }])
    assert.throws(() => decodeBindingChannelName(invalid), /invalid/)
})
