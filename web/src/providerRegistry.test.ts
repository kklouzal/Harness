import assert from 'node:assert/strict'
import test from 'node:test'
import {
  decodeProviderStatus,
  decodeRegistryProviderStatus,
  defaultProviderPath,
  defaultRoleEmptyState,
  decodeProviderPlugins,
  decodeProviders as decodeProviderRecords,
  decodeVisibleProviders,
  MAX_PROVIDER_REQUEST_TIMEOUT_SECONDS,
  providerDraft as makeProviderDraft,
  providerModelValue,
  providerRequest as makeProviderRequest,
  providerSupports,
  initialProviderConfiguration,
  providerServesConversations,
  isEnabledChatProvider,
  providerSupportsPurpose,
  providerStatusRequestIsCurrent,
  reorderedProviderIds,
  validateProviderDraft as validateDraft,
  providerCredentialAction,
  providerCredentialOriginChanged,
  providerDefaultRoleBadges,
  providerDefaultRoles,
  providerDefaultRoleServerName,
  providerEligibleForRole,
  providerFormFieldGroups,
  providerEmbeddingChange,
  providerEmbeddingRebuild,
  providerModelFor,
  providerPurposeModelFields,
  providerPurposeNotes,
  defaultProviderTimeoutSeconds,
  registryProviderStatusText,
  withoutProviderCredentialSecrets,
  type ProviderDraft,
  type ProviderRecord,
} from './providerRegistry.ts'

const httpConfigurationFields = [
  {
    key: 'baseUrl', label: 'Base URL', kind: 'httpUrl', required: true,
    helpText: null, minimum: null, maximum: null, maximumLength: 2000,
    projectionName: 'baseUrl',
  },
]

const plugins = decodeProviderPlugins([
  {
    type: 'llama.cpp', displayName: 'llama.cpp', capabilities: 0,
    capabilityNames: ['health'],
    supportedPurposes: ['chat', 'skillLearning', 'compaction', 'memoryCurator', 'embedding'],
    configurationFields: httpConfigurationFields,
  },
  {
    type: 'vllm', displayName: 'vLLM', capabilities: 0,
    capabilityNames: ['health'],
    supportedPurposes: ['chat', 'skillLearning', 'compaction', 'memoryCurator', 'embedding'],
    configurationFields: httpConfigurationFields,
  },
  {
    type: 'codex', displayName: 'Codex', capabilities: 0,
    capabilityNames: ['health', 'authentication', 'interactiveAuthentication'],
    supportedPurposes: ['chat'], configurationFields: [],
  },
  {
    type: 'tensorfold', displayName: 'TensorFold', capabilities: 0,
    capabilityNames: ['health'],
    supportedPurposes: ['chat', 'skillLearning', 'compaction', 'memoryCurator'],
    configurationFields: [
      httpConfigurationFields[0],
      ...['thinkingKeyword', 'thinkingOnValue', 'thinkingOffValue'].map((key) => ({
        key, label: key, kind: 'string', required: false,
        helpText: null, minimum: null, maximum: null,
        maximumLength: key === 'thinkingKeyword' ? 64 : 128, projectionName: null,
      })),
      {
        key: 'thinkingTopLevel', label: 'Send thinking override at request top level',
        kind: 'boolean', required: false, helpText: null, minimum: null, maximum: null,
        maximumLength: null, projectionName: null,
      },
    ],
  },
])
const decodeProviders = (value: unknown) => decodeProviderRecords(value, plugins)
const providerDraft = (provider?: Parameters<typeof makeProviderDraft>[0]) =>
  makeProviderDraft(provider, plugins)
const providerRequest = (draft: Parameters<typeof makeProviderRequest>[0], displayOrder: number) =>
  makeProviderRequest(draft, displayOrder, plugins)
const validateProviderDraft = (draft: Parameters<typeof validateDraft>[0]) =>
  validateDraft(draft, plugins)

test('provider plugin descriptors drive dynamic provider validation and capabilities', () => {
  const plugins = decodeProviderPlugins([{
    type: 'custom',
    displayName: 'Custom',
    capabilities: 0,
    capabilityNames: ['health'],
    supportedPurposes: [],
    configurationFields: [],
  }])
  assert.equal(providerSupports(plugins[0], 'health'), true)
  assert.equal(providerSupports(plugins[0], 'authentication'), false)
  assert.equal(providerSupportsPurpose(plugins[0], 'chat', null), false)
  assert.equal(decodeProviderRecords([rawProvider({
    type: 'custom',
    baseUrl: null,
    embeddingDimensions: null,
    configuration: {},
  })], plugins)[0].type, 'custom')

  assert.throws(() => decodeProviderPlugins([{
    type: 'invalid', displayName: 'Invalid', capabilities: 0,
    capabilityNames: [], supportedPurposes: [],
    configurationFields: [{
      key: 'endpoint', label: 'Endpoint', kind: 'integer', required: true,
      helpText: null, minimum: 1, maximum: 10, maximumLength: null,
      projectionName: 'baseUrl',
    }],
  }]), /bounds are invalid/)

  assert.throws(() => decodeProviderPlugins([{
    type: 'invalid-url-bound', displayName: 'Invalid URL bound', capabilities: 0,
    capabilityNames: [], supportedPurposes: [],
    configurationFields: [{
      key: 'endpoint', label: 'Endpoint', kind: 'httpUrl', required: true,
      helpText: null, minimum: null, maximum: null, maximumLength: 2001,
      projectionName: null,
    }],
  }]), /bounds are invalid/)

  assert.throws(() => decodeProviderPlugins([{
    type: 'blank-help', displayName: 'Blank help', capabilities: 0,
    capabilityNames: [], supportedPurposes: [],
    configurationFields: [{
      key: 'label', label: 'Label', kind: 'string', required: false,
      helpText: ' ', minimum: null, maximum: null, maximumLength: null,
      projectionName: null,
    }],
  }]), /field is invalid/)

  const tooManyFields = Array.from({ length: 101 }, (_, index) => ({
    key: `field${index}`, label: `Field ${index}`, kind: 'string', required: false,
    helpText: null, minimum: null, maximum: null, maximumLength: 100,
    projectionName: null,
  }))
  assert.throws(() => decodeProviderPlugins([{
    type: 'oversized', displayName: 'Oversized', capabilities: 0,
    capabilityNames: [], supportedPurposes: [], configurationFields: tooManyFields,
  }]), /field limit was exceeded/)
})

test('required boolean configuration has an explicit false default and request value', () => {
  const booleanPlugins = decodeProviderPlugins([{
    type: 'custom', displayName: 'Custom', capabilities: 0,
    capabilityNames: [], supportedPurposes: [],
    configurationFields: [{
      key: 'trace', label: 'Trace', kind: 'boolean', required: true,
      helpText: null, minimum: null, maximum: null, maximumLength: null,
      projectionName: null,
    }],
  }])
  const draft = makeProviderDraft(undefined, booleanPlugins)
  Object.assign(draft, { name: 'Custom', model: 'model' })
  assert.equal(draft.configuration.trace, false)
  assert.deepEqual(validateDraft(draft, booleanPlugins), {})
  assert.deepEqual(makeProviderRequest(draft, 0, booleanPlugins).configuration, { trace: false })
  assert.ok(validateDraft({ ...draft, configuration: {} }, booleanPlugins).configuration?.trace)
})

test('provider workflow eligibility mirrors the server capability contract', () => {
  const descriptor = (supportedPurposes: ('chat' | 'compaction' | 'memoryCurator' | 'embedding')[]) => ({
    type: 'custom', displayName: 'Custom', capabilities: 0,
    capabilityNames: [], supportedPurposes,
    configurationFields: [],
  })
  assert.equal(providerSupportsPurpose(descriptor(['chat']), 'chat', null), true)
  assert.equal(providerSupportsPurpose(descriptor([]), 'chat', null), false)
  assert.equal(providerSupportsPurpose(descriptor([]), 'compaction', null), false)
  assert.equal(providerSupportsPurpose(descriptor(['compaction']), 'compaction', null), true)
  assert.equal(providerSupportsPurpose(descriptor(['memoryCurator']), 'memoryCurator', null), true)
})

const rawProvider = (overrides: Record<string, unknown> = {}) => ({
  id: 'provider-1',
  ownerUserId: 'must-not-enter-frontend-state',
  name: 'Local',
  type: 'llama.cpp',
  baseUrl: 'http://local.invalid/root/',
  model: 'model.gguf',
  requestTimeoutSeconds: 120,
  enabled: true,
  displayOrder: 0,
  isDefaultChat: true,
  isDefaultCompaction: false,
  isDefaultMemoryCurator: false,
  isDefaultEmbedding: false,
  isDefaultSpeechToText: false,
  isDefaultTextToSpeech: false,
  embeddingDimensions: null,
  configuration: { baseUrl: 'http://local.invalid/root/' },
  credential: { configured: false, kind: 'none', username: null },
  ...overrides,
})

test('provider decoding orders records and omits owner ids', () => {
  const decoded = decodeProviders([
    rawProvider({ id: 'provider-2', displayOrder: 1 }),
    rawProvider(),
  ])
  assert.deepEqual(decoded.map((provider) => provider.id), ['provider-1', 'provider-2'])
  assert.equal('ownerUserId' in decoded[0], false)
})

test('provider decoding accepts first-class vLLM records', () => {
  const [provider] = decodeProviders([rawProvider({ type: 'vllm' })])
  assert.equal(provider.type, 'vllm')
})

test('TensorFold records round-trip through descriptor-driven configuration and background roles', () => {
  const baseUrl = 'http://192.168.1.50:8888/v1/'
  const configuration = {
    baseUrl, thinkingKeyword: 'enable_thinking', thinkingOnValue: 'true',
    thinkingOffValue: 'false', thinkingTopLevel: false,
  }
  const [provider] = decodeProviders([rawProvider({
    type: 'tensorfold', name: 'TensorFold', model: 'Qwen3.8-Flash-Next',
    baseUrl, configuration,
    isDefaultSkillLearning: true,
    isDefaultCompaction: true, isDefaultMemoryCurator: true,
  })])
  const draft = providerDraft(provider)
  assert.deepEqual(validateProviderDraft(draft), {})
  assert.deepEqual(providerRequest(draft, 0), {
    name: 'TensorFold', type: 'tensorfold', model: 'Qwen3.8-Flash-Next',
    requestTimeoutSeconds: 120, enabled: true, displayOrder: 0,
    configuration,
  })
  assert.equal(provider.isDefaultSkillLearning, true)
  assert.equal(provider.isDefaultCompaction, true)
  assert.equal(provider.isDefaultMemoryCurator, true)
  const plugin = plugins.find((item) => item.type === 'tensorfold')
  assert.equal(plugin?.displayName, 'TensorFold')
  for (const purpose of ['chat', 'skillLearning', 'compaction', 'memoryCurator'] as const) {
    assert.equal(providerSupportsPurpose(plugin, purpose, null), true)
  }
  for (const purpose of ['embedding', 'speechToText', 'textToSpeech', 'imageGeneration'] as const) {
    assert.equal(providerSupportsPurpose(plugin, purpose, null), false)
  }
  assert.equal(providerSupports(plugin, 'health'), true)
  assert.equal(providerSupports(plugin, 'interactiveAuthentication'), false)
  assert.ok(validateProviderDraft({ ...draft, configuration: { baseUrl: '' } }).configuration?.baseUrl)
})

test('provider timeouts accept the shared maximum of a day and refuse longer values', () => {
  assert.equal(MAX_PROVIDER_REQUEST_TIMEOUT_SECONDS, 86_400)
  const [provider] = decodeProviders([rawProvider({ requestTimeoutSeconds: 86_400 })])
  assert.equal(provider.requestTimeoutSeconds, 86_400)
  const draft = providerDraft(provider)
  assert.deepEqual(validateProviderDraft(draft), {})
  assert.equal(providerRequest(draft, 0).requestTimeoutSeconds, 86_400)
  assert.equal(validateProviderDraft({ ...draft, requestTimeoutSeconds: '86401' }).requestTimeoutSeconds,
    'Enter a whole number from 1 to 86,400.')
})

test('provider decoding enforces plugin-specific URL bounds', () => {
  const boundedPlugins = decodeProviderPlugins([{
    type: 'custom', displayName: 'Custom', capabilities: 0,
    capabilityNames: [], supportedPurposes: [],
    configurationFields: [{
      key: 'endpoint', label: 'Endpoint', kind: 'httpUrl', required: true,
      helpText: null, minimum: null, maximum: null, maximumLength: 20,
      projectionName: null,
    }],
  }])
  assert.throws(() => decodeProviderRecords([rawProvider({
    type: 'custom', baseUrl: null, embeddingDimensions: null,
    configuration: { endpoint: 'https://custom.invalid/api' },
  })], boundedPlugins), /base URL is invalid/)
})

test('provider decoding accepts nullable local Codex records', () => {
  const [provider] = decodeProviders([rawProvider({
    type: 'codex',
    baseUrl: null,
    model: 'gpt-5.6-codex',
    embeddingDimensions: null,
    configuration: {},
  })])
  assert.equal(provider.type, 'codex')
  assert.equal(provider.baseUrl, null)
  assert.equal(provider.embeddingDimensions, null)
})

test('provider decoding rejects unsupported and malformed records', () => {
  assert.throws(() => decodeProviders({}), /invalid response/)
  assert.throws(() => decodeProviders([rawProvider({ type: 'plugin' })]), /unsupported type/)
  assert.throws(() => decodeProviders([rawProvider({ enabled: 'yes' })]), /state is invalid/)
  assert.throws(() => decodeProviders([rawProvider({ isDefaultMemoryCurator: undefined })]), /state is invalid/)
  assert.throws(() => decodeProviders([rawProvider({ id: '' })]), /id is invalid/)
  assert.throws(() => decodeProviders([rawProvider({ requestTimeoutSeconds: 86_401 })]), /timeout is invalid/)
  assert.throws(() => decodeProviders([rawProvider({ type: 'codex', baseUrl: 'https://invalid.example/', configuration: {} })]), /base URL is invalid/)
  assert.throws(() => decodeProviders([rawProvider({ embeddingDimensions: 0 })]), /embedding dimensions are invalid/)
  assert.throws(() => decodeProviders([rawProvider({ type: 'vllm', baseUrl: null, configuration: {} })]), /required/)
  assert.throws(() => decodeProviders([rawProvider({ name: ` ${'x'.repeat(2)}` })]), /name is invalid/)
  assert.throws(() => decodeProviders([rawProvider({ model: 'x'.repeat(501) })]), /model is invalid/)
  assert.throws(() => decodeProviders([rawProvider({ baseUrl: 'https://user@host/' })]), /base URL is invalid/)
  assert.throws(() => decodeProviders([rawProvider(), rawProvider()]), /duplicate IDs/)
})

test('provider decoding retains the memory-curator default flag', () => {
  const [provider] = decodeProviders([rawProvider({ isDefaultMemoryCurator: true })])
  assert.equal(provider.isDefaultMemoryCurator, true)
})

test('the skill-learning selection is read with its provider', () => {
  const [provider] = decodeProviders([rawProvider({ isDefaultSkillLearning: true })])
  assert.equal(provider.isDefaultSkillLearning, true)
  assert.equal(decodeProviders([rawProvider()])[0].isDefaultSkillLearning, false)
  assert.throws(() => decodeProviders([rawProvider({ isDefaultSkillLearning: 'true' })]), /state is invalid/)
  assert.equal(providerSupportsPurpose(plugins[0], 'skillLearning', null), true)
  assert.equal(providerSupportsPurpose(plugins[2], 'skillLearning', null), false)
  assert.equal(defaultProviderPath('skill-learning', 'provider-1'), '/api/providers/default-skill-learning/provider-1')
  assert.equal(defaultProviderPath('skill-learning', '../provider/1'), '/api/providers/default-skill-learning/..%2Fprovider%2F1')
  assert.equal(defaultProviderPath('skill-learning'), '/api/providers/default-skill-learning')
})

test('memory-curator default actions use the provider registry API routes', () => {
  assert.equal(defaultProviderPath('memory-curator', 'provider-1'), '/api/providers/default-memory-curator/provider-1')
  assert.equal(defaultProviderPath('memory-curator', '../provider/1'), '/api/providers/default-memory-curator/..%2Fprovider%2F1')
  assert.equal(defaultProviderPath('memory-curator'), '/api/providers/default-memory-curator')
})

test('speech default actions use the provider registry API routes', () => {
  assert.equal(defaultProviderPath('speech-to-text', 'provider-1'), '/api/providers/default-speech-to-text/provider-1')
  assert.equal(defaultProviderPath('speech-to-text'), '/api/providers/default-speech-to-text')
  assert.equal(defaultProviderPath('text-to-speech', 'provider-1'), '/api/providers/default-text-to-speech/provider-1')
  assert.equal(defaultProviderPath('speech-to-text', '../provider/1'), '/api/providers/default-speech-to-text/..%2Fprovider%2F1')
  assert.equal(defaultProviderPath('text-to-speech', '../provider/1'), '/api/providers/default-text-to-speech/..%2Fprovider%2F1')
  assert.equal(defaultProviderPath('text-to-speech'), '/api/providers/default-text-to-speech')
})

test('image generation is a descriptor-driven optional role, not a chat provider', () => {
  const imagePlugins = decodeProviderPlugins([{
    type: 'automatic1111', displayName: 'AUTOMATIC1111', capabilities: 0,
    capabilityNames: ['health'], supportedPurposes: ['imageGeneration'],
    configurationFields: [httpConfigurationFields[0]],
  }])
  assert.equal(providerSupportsPurpose(imagePlugins[0], 'imageGeneration', null), true)
  assert.equal(providerSupportsPurpose(imagePlugins[0], 'chat', null), false)
  assert.equal(providerSupportsPurpose(imagePlugins[0], 'compaction', null), false)
  assert.equal(providerSupportsPurpose(plugins[0], 'imageGeneration', null), false)
  assert.equal(providerSupportsPurpose(undefined, 'imageGeneration', null), false)

  const [provider] = decodeProviderRecords([rawProvider({
    type: 'automatic1111', isDefaultChat: false, isDefaultImageGeneration: true,
  })], imagePlugins)
  assert.equal(provider.isDefaultImageGeneration, true)
  assert.equal(provider.isDefaultChat, false)
  const draft = makeProviderDraft(provider, imagePlugins)
  assert.equal(draft.model, 'last-generation')
  assert.deepEqual(validateDraft(draft, imagePlugins), {})
  assert.equal(makeProviderRequest(draft, 0, imagePlugins).type, 'automatic1111')
  assert.equal(makeProviderRequest(draft, 0, imagePlugins).model, 'last-generation')
  assert.deepEqual(makeProviderRequest(draft, 0, imagePlugins).configuration,
    { baseUrl: 'http://local.invalid/root/' })
})

test('A1111 drafts and requests use snapshot replay instead of legacy model/settings', () => {
  const imagePlugins = decodeProviderPlugins([{
    type: 'automatic1111', displayName: 'AUTOMATIC1111', capabilities: 0,
    capabilityNames: ['health'], supportedPurposes: ['imageGeneration'],
    configurationFields: [httpConfigurationFields[0]],
  }])
  const fresh = makeProviderDraft(undefined, imagePlugins)
  assert.equal(fresh.model, 'last-generation')
  const draft = {
    ...fresh, name: 'GB10', model: '',
    configuration: { baseUrl: 'http://local.invalid/', width: '512', steps: '30' },
  }
  assert.deepEqual(validateDraft(draft, imagePlugins), {})
  const request = makeProviderRequest(draft, 0, imagePlugins)
  assert.equal(request.model, 'last-generation')
  assert.deepEqual(request.configuration, { baseUrl: 'http://local.invalid/' })
  assert.equal(providerModelValue('automatic1111', 'old-checkpoint'), 'last-generation')
  assert.equal(providerModelValue('openai-compatible', ' chat-model '), 'chat-model')
  assert.equal(providerModelValue('openai-compatible', ''), '')
  assert.ok(validateDraft({ ...draft, type: plugins[0].type }, plugins).model)
})

test('image default parsing supports older responses and rejects malformed flags', () => {
  assert.equal(decodeProviders([rawProvider()])[0].isDefaultImageGeneration, false)
  assert.equal(decodeProviders([rawProvider({ isDefaultImageGeneration: false })])[0].isDefaultImageGeneration, false)
  assert.throws(() => decodeProviders([rawProvider({ isDefaultImageGeneration: 'true' })]),
    /state is invalid/)
})

test('image default actions use encoded provider IDs and support clearing', () => {
  assert.equal(defaultProviderPath('image-generation', 'provider-1'),
    '/api/providers/default-image-generation/provider-1')
  assert.equal(defaultProviderPath('image-generation', '../provider/1'),
    '/api/providers/default-image-generation/..%2Fprovider%2F1')
  assert.equal(defaultProviderPath('image-generation'), '/api/providers/default-image-generation')
})

test('provider validation mirrors registry input bounds', () => {
  const valid = providerDraft()
  Object.assign(valid, {
    name: ' Local provider ',
    configuration: { baseUrl: 'https://provider.invalid/api' },
    model: ' local-model ',
    requestTimeoutSeconds: '31',
  })
  assert.deepEqual(validateProviderDraft(valid), {})
  assert.deepEqual(providerRequest(valid, 2), {
    name: 'Local provider',
    type: 'llama.cpp',
    model: 'local-model',
    requestTimeoutSeconds: 31,
    enabled: true,
    displayOrder: 2,
    configuration: { baseUrl: 'https://provider.invalid/api' },
  })

  assert.ok(validateProviderDraft({ ...valid, name: ' ', model: '', configuration: { baseUrl: 'ftp://host' }, requestTimeoutSeconds: '0' }).name)
  assert.ok(validateProviderDraft({ ...valid, configuration: { baseUrl: 'https://user@host/path' } }).configuration?.baseUrl)
  assert.ok(validateProviderDraft({ ...valid, configuration: { baseUrl: 'https://host/path?secret=yes' } }).configuration?.baseUrl)
  assert.ok(validateProviderDraft({ ...valid, configuration: { baseUrl: `https://host/${'x'.repeat(2000)}` } }).configuration?.baseUrl)
})

test('provider validation and requests preserve a selected vLLM type', () => {
  const draft = {
    ...providerDraft(),
    name: 'Local vLLM',
    type: 'vllm' as const,
    configuration: { baseUrl: 'http://provider.invalid' },
    model: 'model',
  }
  assert.deepEqual(validateProviderDraft(draft), {})
  assert.equal(providerRequest(draft, 0).type, 'vllm')
})

test('Codex drafts use the backend local-app-server request shape', () => {
  const draft = {
    ...providerDraft(),
    name: 'Codex subscription',
    type: 'codex' as const,
    model: 'gpt-5.6-codex',
  }
  assert.deepEqual(validateProviderDraft(draft), {})
  assert.deepEqual(providerRequest(draft, 1), {
    name: 'Codex subscription',
    type: 'codex',
    model: 'gpt-5.6-codex',
    // The draft's default for a conversation type (the first plugin here).
    requestTimeoutSeconds: 900,
    enabled: true,
    displayOrder: 1,
    configuration: {},
  })
})

test('HTTP provider drafts retain URL validation', () => {
  const draft = {
    ...providerDraft(),
    name: 'HTTP embeddings',
    type: 'llama.cpp' as const,
    configuration: {
      baseUrl: 'https://provider.invalid',
    },
    model: 'embedding-model',
  }
  assert.deepEqual(validateProviderDraft(draft), {})
  assert.deepEqual(providerRequest(draft, 0).configuration, {
    baseUrl: 'https://provider.invalid',
  })
  assert.ok(validateProviderDraft({ ...draft, configuration: { baseUrl: '' } }).configuration?.baseUrl)
})

test('provider reordering swaps adjacent records and rejects boundaries', () => {
  const providers = decodeProviders([
    rawProvider(),
    rawProvider({ id: 'provider-2', displayOrder: 1 }),
    rawProvider({ id: 'provider-3', displayOrder: 2 }),
  ])
  assert.deepEqual(reorderedProviderIds(providers, 'provider-2', -1), ['provider-2', 'provider-1', 'provider-3'])
  assert.deepEqual(reorderedProviderIds(providers, 'provider-2', 1), ['provider-1', 'provider-3', 'provider-2'])
  assert.equal(reorderedProviderIds(providers, 'provider-1', -1), null)
})

test('provider status completion is accepted only for the latest selected-provider request', () => {
  const requestA = { generation: 4, providerId: 'provider-a' }
  const requestB = { generation: 5, providerId: 'provider-b' }
  assert.equal(providerStatusRequestIsCurrent(requestB, requestB, 'provider-b'), true)
  assert.equal(providerStatusRequestIsCurrent(requestA, requestB, 'provider-b'), false)
  assert.equal(providerStatusRequestIsCurrent(requestB, requestB, 'provider-a'), false)
  assert.equal(providerStatusRequestIsCurrent(requestB, null, 'provider-b'), false)
})

test('a stale provider status completion cannot clear current loading state', () => {
  const staleRequest = { generation: 8, providerId: 'provider-a' }
  const currentRequest = { generation: 9, providerId: 'provider-b' }
  let loading = true
  if (providerStatusRequestIsCurrent(staleRequest, currentRequest, 'provider-b')) loading = false
  assert.equal(loading, true)
  if (providerStatusRequestIsCurrent(currentRequest, currentRequest, 'provider-b')) loading = false
  assert.equal(loading, false)
})

test('default-role routes come from one builder for every registered role', async () => {
  const { defaultProviderPath } = await import('./providerRegistry.ts')
  // The instance's Chat default has an administrative route; a person's preference is Account's.
  assert.equal(defaultProviderPath('chat'), '/api/admin/providers/default-chat')
  assert.equal(defaultProviderPath('chat', 'a/b?c'), '/api/admin/providers/default-chat/a%2Fb%3Fc')
  for (const role of ['compaction', 'embedding', 'image-generation', 'memory-curator',
    'skill-learning', 'speech-to-text', 'text-to-speech'] as const) {
    assert.equal(defaultProviderPath(role), `/api/providers/default-${role}`)
    assert.equal(defaultProviderPath(role, 'a/b?c'), `/api/providers/default-${role}/a%2Fb%3Fc`)
  }
})

const globalStatus = { provider: 'llama.cpp', model: 'model.gguf', status: 'reachable', contextMaximum: 32768,
  contextCapabilityStatus: 'available', compatibilityStatus: 'compatible', reservedCompletionTokens: 4096,
  exactPromptCountingStatus: 'not_probed' }

test('the default provider status keeps the server context invariant', () => {
  assert.deepEqual(decodeProviderStatus(globalStatus), { ...globalStatus, providerId: null, providerRuntime: null })
  assert.equal(decodeProviderStatus({ ...globalStatus, providerId: 'p-1' }).providerId, 'p-1')
  assert.deepEqual(decodeProviderStatus({ ...globalStatus, contextMaximum: null, contextCapabilityStatus: 'unavailable',
    compatibilityStatus: 'unavailable' }).contextMaximum, null)
  for (const invalid of [{ ...globalStatus, status: 'ok' }, { ...globalStatus, contextMaximum: null },
    { ...globalStatus, contextCapabilityStatus: 'supported' }, { ...globalStatus, reservedCompletionTokens: 0 },
    { ...globalStatus, compatibilityStatus: 'fine' }, { ...globalStatus, contextMaximum: 1.5 }])
    assert.throws(() => decodeProviderStatus(invalid), /Provider status returned an invalid response/)
})

test('a registry provider status must name the requested provider and carry valid metadata', () => {
  const metadata = { capability: { status: 'inconsistent', contextMaximum: null }, compatibility: { status: 'incompatible', detail: 'old server' } }
  assert.deepEqual(decodeRegistryProviderStatus({ providerId: 'p1', status: 'unavailable', metadata: null }, 'p1').metadata, null)
  assert.deepEqual(decodeRegistryProviderStatus({ providerId: 'p1', status: 'reachable', metadata }, 'p1').metadata, metadata)
  for (const status of ['unknown', 'signed_in', 'sign_in_required'])
    assert.equal(decodeRegistryProviderStatus({ providerId: 'p1', status, metadata: null }, 'p1').status, status)
  assert.throws(() => decodeRegistryProviderStatus({ providerId: 'p1', status: 'made-up', metadata: null }, 'p1'))
  assert.throws(() => decodeRegistryProviderStatus({ providerId: 'p2', status: 'reachable', metadata: null }, 'p1'), /invalid response/)
  assert.throws(() => decodeRegistryProviderStatus({ providerId: 'p1', status: 'reachable',
    metadata: { ...metadata, capability: { status: 'available', contextMaximum: null } } }, 'p1'), /invalid context metadata/)
})

const runtime = {
  status: 'available', observedAt: '2026-10-15T12:00:03.5+00:00', serverVersion: '0.6.7', backend: 'cuda',
  instanceId: '3f9c2a', startedAt: '2026-10-15T10:44:38.4+00:00', lanes: 4, requestsInFlight: 1,
  requestsRunning: 1, requestsWaiting: 0, heldForMemory: false, kvUsageRatio: 0.25, kvFreeTokensEstimate: 375,
  prefixCacheEntries: 5, prefixCacheCapacity: 8, prefixCacheTokens: 412000,
  backgroundDeferral: '1 in flight, 1/4 lanes running, 0 waiting',
}

test('the TensorFold runtime view is optional, typed and never coerced', () => {
  assert.deepEqual(decodeProviderStatus({ ...globalStatus, providerRuntime: runtime }).providerRuntime, runtime)
  assert.equal(decodeProviderStatus({ ...globalStatus, providerRuntime: null }).providerRuntime, null)
  const sparse = decodeProviderStatus({ ...globalStatus,
    providerRuntime: { status: 'unsupported', observedAt: runtime.observedAt } }).providerRuntime
  assert.equal(sparse?.status, 'unsupported')
  assert.equal(sparse?.requestsRunning, null)
  assert.equal(sparse?.backgroundDeferral, null)
  for (const invalid of [{ ...runtime, status: 'fine' }, { ...runtime, observedAt: 'yesterday' },
    { ...runtime, requestsRunning: -1 }, { ...runtime, lanes: '4' }, { ...runtime, kvUsageRatio: Number.NaN },
    { ...runtime, heldForMemory: 'no' }, { ...runtime, serverVersion: 6 }, { ...runtime, startedAt: 'soon' },
    'available'])
    assert.throws(() => decodeProviderStatus({ ...globalStatus, providerRuntime: invalid }),
      /invalid runtime view/)
})

test('the visible union decodes without any shared endpoint or configuration', async () => {
  const { decodeVisibleProviders, decodeSharedProviderCatalog } = await import('./providerRegistry.ts')
  const visible = (overrides: Record<string, unknown>) => ({
    id: 'p1', scope: 'instance', name: 'Shared', type: 'vllm', model: 'm', requestTimeoutSeconds: 120, enabled: true, displayOrder: 0,
    embeddingDimensions: null, configuration: null, isDefaultChat: true, isDefaultCompaction: false, isDefaultMemoryCurator: false,
    isDefaultEmbedding: false, isDefaultSpeechToText: false, isDefaultTextToSpeech: false, isDefaultImageGeneration: false,
    isDefaultSkillLearning: false, isPersonalDefaultChat: false, ...overrides,
  })
  const [shared, native] = decodeVisibleProviders([visible({}), visible({ id: 'p2', scope: 'personal', type: 'codex', configuration: {} })], plugins)
  assert.equal(shared!.scope, 'instance')
  assert.equal(shared!.baseUrl, null)
  assert.deepEqual(shared!.configuration, {})
  assert.equal(native!.scope, 'personal')
  assert.throws(() => decodeVisibleProviders([visible({ scope: 'mine' })], plugins), /scope is invalid/)
  assert.throws(() => decodeVisibleProviders([visible({ type: 'plugin' })], plugins), /unsupported type/)
  assert.throws(() => decodeVisibleProviders([visible({}), visible({})], plugins), /duplicate IDs/)
  assert.deepEqual(decodeSharedProviderCatalog({ providers: [], unavailableDefaultRoles: ['compaction'] }, plugins).unavailableDefaultRoles, ['compaction'])
  assert.throws(() => decodeSharedProviderCatalog([], plugins), /invalid response/)
})

// ---- Write-only credentials of shared HTTP providers ----

const none = { configured: false, kind: 'none', username: null }
const storedBasic = { configured: true, kind: 'basic', username: 'admin' }
const savedHttp = (credential: Record<string, unknown> = storedBasic, overrides: Record<string, unknown> = {}) =>
  decodeProviders([rawProvider({ credential, ...overrides })])[0]!
const credentialOf = (draft: ProviderDraft, saved?: ProviderRecord) => makeProviderRequest(draft, 0, plugins, saved).credential
const withCredential = (draft: ProviderDraft, change: Partial<ProviderDraft['credential']>): ProviderDraft =>
  ({ ...draft, credential: { ...draft.credential, ...change } })
const withBaseUrl = (draft: ProviderDraft, baseUrl: string): ProviderDraft => ({ ...draft, configuration: { ...draft.configuration, baseUrl } })

test('the shared catalog credential view decodes strictly and never carries a secret', () => {
  assert.deepEqual(savedHttp().credential, storedBasic)
  assert.deepEqual(savedHttp(none).credential, none)
  assert.deepEqual(savedHttp({ configured: true, kind: 'bearer', username: null }).credential, { configured: true, kind: 'bearer', username: null })
  assert.deepEqual(savedHttp({ configured: true, kind: 'headers', username: null }).credential, { configured: true, kind: 'headers', username: null })
  // The consumer view does not report credentials.
  assert.equal(decodeVisibleProvidersForTest()[0]!.credential, null)
  for (const invalid of [undefined, null, { configured: true, kind: 'none', username: null }, { configured: false, kind: 'basic', username: 'admin' },
    { configured: true, kind: 'oauth', username: null }, { configured: 'yes', kind: 'none', username: null }])
    assert.throws(() => decodeProviders([rawProvider({ credential: invalid })]), /credential is invalid/)
  for (const username of [7, '', 'a:b', 'tab\there', ' admin', 'x'.repeat(257)])
    assert.throws(() => savedHttp({ configured: true, kind: 'basic', username }), /username is invalid/)
  // A basic credential the server cannot decrypt (no key, another key) comes without its username; the registry still loads.
  const unreadable = { configured: true, kind: 'basic', username: null }
  assert.deepEqual(savedHttp(unreadable).credential, unreadable)
  assert.deepEqual(providerDraft(savedHttp(unreadable)).credential,
    { kind: 'basic', action: 'keep', username: '', password: '', token: '', headers: [{ name: '', value: '' }] })
  assert.throws(() => savedHttp({ configured: true, kind: 'bearer', username: 'admin' }), /username is invalid/)
  // Native kinds take no credential.
  assert.throws(() => savedHttp({ configured: true, kind: 'bearer', username: null }, { type: 'codex', baseUrl: null, configuration: {} }), /credential is invalid/)
  assert.deepEqual(savedHttp(none, { type: 'codex', baseUrl: null, configuration: {} }).credential, none)
})

function decodeVisibleProvidersForTest() {
  return decodeVisibleProviders([{ id: 'p1', scope: 'instance', name: 'Shared', type: 'vllm', model: 'm', requestTimeoutSeconds: 120, enabled: true,
    displayOrder: 0, embeddingDimensions: null, configuration: null, isDefaultChat: true, isDefaultCompaction: false, isDefaultMemoryCurator: false,
    isDefaultEmbedding: false, isDefaultSpeechToText: false, isDefaultTextToSpeech: false, isDefaultImageGeneration: false,
    isDefaultSkillLearning: false }], plugins)
}

test('an edit form shows a stored credential as configured, never with its values', () => {
  const draft = providerDraft(savedHttp())
  assert.deepEqual(draft.credential, { kind: 'basic', action: 'keep', username: 'admin', password: '', token: '', headers: [{ name: '', value: '' }] })
  assert.deepEqual(providerDraft(savedHttp({ configured: true, kind: 'bearer', username: null })).credential.kind, 'bearer')
  assert.deepEqual(providerDraft(savedHttp(none)).credential, { kind: 'none', action: 'replace', username: '', password: '', token: '', headers: [{ name: '', value: '' }] })
})

test('keep and remove carry no credential values; replace carries exactly its kind\'s fields', () => {
  const saved = savedHttp()
  const draft = providerDraft(saved)
  assert.deepEqual(credentialOf(draft, saved), { action: 'keep' })
  // Typed leftovers never travel with keep or remove.
  const typed = withCredential(draft, { password: 'p4ss', token: 'tok', headers: [{ name: 'X-Key', value: 'v' }] })
  assert.deepEqual(credentialOf(typed, saved), { action: 'keep' })
  assert.deepEqual(credentialOf(withCredential(typed, { action: 'remove' }), saved), { action: 'remove' })
  assert.deepEqual(credentialOf(withCredential(typed, { action: 'replace' }), saved), { action: 'replace', kind: 'basic', username: 'admin', password: 'p4ss' })
  // Another method replaces the stored one; None removes it.
  assert.deepEqual(credentialOf(withCredential(typed, { kind: 'bearer', action: 'keep' }), saved), { action: 'replace', kind: 'bearer', token: 'tok' })
  assert.deepEqual(credentialOf(withCredential(typed, { kind: 'headers', headers: [{ name: ' X-Key ', value: 'v' }, { name: 'Authorization', value: 'Token t' }] }), saved),
    { action: 'replace', kind: 'headers', headers: { 'X-Key': 'v', Authorization: 'Token t' } })
  assert.deepEqual(credentialOf(withCredential(typed, { kind: 'none' }), saved), { action: 'remove' })
  // Without a stored credential an edit keeps nothing.
  const bare = savedHttp(none)
  assert.deepEqual(credentialOf(providerDraft(bare), bare), { action: 'keep' })
})

test('a new provider sends a credential only to store one; native kinds never send one', () => {
  const fresh = { ...providerDraft(), name: 'New', model: 'm', configuration: { baseUrl: 'http://local.invalid' } }
  assert.equal('credential' in makeProviderRequest(fresh, 0, plugins), false)
  assert.deepEqual(credentialOf(withCredential(fresh, { kind: 'bearer', token: 'tok' })), { action: 'replace', kind: 'bearer', token: 'tok' })
  const codex = withCredential({ ...fresh, type: 'codex', configuration: {} }, { kind: 'bearer', token: 'tok' })
  assert.equal('credential' in makeProviderRequest(codex, 0, plugins), false)
  assert.equal(validateDraft(codex, plugins).credential, undefined)
  const codexSaved = savedHttp(none, { type: 'codex', baseUrl: null, configuration: {} })
  assert.equal('credential' in makeProviderRequest(providerDraft(codexSaved), 0, plugins, codexSaved), false)
})

test('a changed base URL origin cannot keep a stored credential', () => {
  const saved = savedHttp() // http://local.invalid/root/
  const draft = providerDraft(saved)
  assert.equal(providerCredentialOriginChanged(withBaseUrl(draft, 'http://local.invalid/other/'), saved, plugins), false)
  assert.equal(providerCredentialAction(withBaseUrl(draft, 'http://LOCAL.invalid:80/other/'), saved, plugins), 'keep')
  for (const moved of ['https://local.invalid/root/', 'http://other.invalid/root/', 'http://local.invalid:8080/root/', 'not a url']) {
    const changed = withBaseUrl(draft, moved)
    assert.equal(providerCredentialOriginChanged(changed, saved, plugins), true, moved)
    // Keep turns into replace, which then needs the new values.
    assert.equal(providerCredentialAction(changed, saved, plugins), 'replace', moved)
    assert.equal(providerCredentialAction(withCredential(changed, { action: 'remove' }), saved, plugins), 'remove', moved)
  }
  const moved = withBaseUrl(draft, 'http://other.invalid/root/')
  assert.equal(validateDraft(moved, plugins, saved).credential, 'Enter the password.')
  assert.deepEqual(credentialOf(withCredential(moved, { password: 'p4ss' }), saved), { action: 'replace', kind: 'basic', username: 'admin', password: 'p4ss' })
  assert.deepEqual(credentialOf(withCredential(moved, { action: 'remove' }), saved), { action: 'remove' })
  // Nothing stored: nothing to protect.
  const bare = savedHttp(none)
  assert.equal(providerCredentialAction(withBaseUrl(providerDraft(bare), 'http://other.invalid/'), bare, plugins), 'keep')
})

test('credential values are checked against the server bounds before saving', () => {
  const fresh = { ...providerDraft(), name: 'New', model: 'm', configuration: { baseUrl: 'http://local.invalid' } }
  const check = (change: Partial<ProviderDraft['credential']>) => validateDraft(withCredential(fresh, change), plugins).credential
  assert.equal(check({ kind: 'basic', username: 'admin', password: 'p4ss word' }), undefined)
  assert.equal(check({ kind: 'basic', username: '', password: 'x' }), 'Enter the username.')
  assert.match(check({ kind: 'basic', username: 'a:b', password: 'x' })!, /colon/)
  assert.match(check({ kind: 'basic', username: 'admin ', password: 'x' })!, /surrounding spaces/)
  assert.match(check({ kind: 'basic', username: 'a\u0085b', password: 'x' })!, /control characters/)
  assert.match(check({ kind: 'basic', username: 'u'.repeat(257), password: 'x' })!, /1–256/)
  assert.equal(check({ kind: 'basic', username: 'admin', password: '' }), 'Enter the password.')
  assert.match(check({ kind: 'basic', username: 'admin', password: 'line\nbreak' })!, /control characters/)
  assert.match(check({ kind: 'basic', username: 'admin', password: 'p'.repeat(4097) })!, /1–4,096/)
  assert.equal(check({ kind: 'bearer', token: '' }), 'Enter the bearer token.')
  assert.match(check({ kind: 'bearer', token: 'a b' })!, /without spaces/)
  assert.match(check({ kind: 'bearer', token: 't'.repeat(16385) })!, /16,384/)
  assert.equal(check({ kind: 'headers', headers: [{ name: 'Authorization', value: 'Token t' }] }), undefined)
  assert.equal(check({ kind: 'headers', headers: [] }), 'Add at least one header.')
  assert.equal(check({ kind: 'headers', headers: [{ name: 'Host', value: 'evil' }] }), 'Harness sets the Host header itself; it cannot be configured.')
  // Content headers stay with the request body in .NET, so the server refuses them too.
  assert.equal(check({ kind: 'headers', headers: [{ name: 'Content-Language', value: 'en' }] }), 'Harness sets the Content-Language header itself; it cannot be configured.')
  assert.ok(check({ kind: 'headers', headers: [{ name: 'Proxy-Authorization', value: 'x' }] }))
  assert.match(check({ kind: 'headers', headers: [{ name: 'X-Key', value: 'a' }, { name: 'x-key', value: 'b' }] })!, /twice/)
  assert.match(check({ kind: 'headers', headers: [{ name: 'X-Key', value: ' padded' }] })!, /surrounding spaces/)
  assert.match(check({ kind: 'headers', headers: Array.from({ length: 33 }, (_, index) => ({ name: `X-H${index}`, value: 'v' })) })!, /At most 32/)
  // Keeping or removing needs no value.
  const saved = savedHttp()
  assert.deepEqual(validateDraft(providerDraft(saved), plugins, saved), {})
})

test('clearing typed secrets keeps the username, header names and the rest of the draft', () => {
  const draft = withCredential(providerDraft(savedHttp()), { action: 'replace', password: 'p4ss', token: 'tok', headers: [{ name: 'X-Key', value: 'v' }] })
  const cleared = withoutProviderCredentialSecrets(draft)
  assert.deepEqual(cleared.credential, { kind: 'basic', action: 'replace', username: 'admin', password: '', token: '', headers: [{ name: 'X-Key', value: '' }] })
  assert.equal(cleared.name, draft.name)
  assert.equal(withoutProviderCredentialSecrets(cleared), cleared)
})

test('a base URL ending in /v1 is refused except for TensorFold, which splits its routes there', () => {
  const fresh = { ...providerDraft(), name: 'New', model: 'm' }
  for (const type of ['llama.cpp', 'vllm']) for (const baseUrl of ['http://host:8080/v1', 'http://host:8080/v1/', 'http://host/api/v1', 'http://host/V1/'])
    assert.equal(validateDraft({ ...fresh, type, configuration: { baseUrl } }, plugins).configuration?.baseUrl,
      'Enter the server address without /v1; Harness adds it.', `${type} ${baseUrl}`)
  for (const baseUrl of ['http://host:8080', 'http://host/v1beta', 'http://host/v10/'])
    assert.equal(validateDraft({ ...fresh, configuration: { baseUrl } }, plugins).configuration, undefined, baseUrl)
  assert.equal(validateDraft({ ...fresh, type: 'tensorfold', configuration: { baseUrl: 'http://host:8888/v1/' } }, plugins).configuration, undefined)
})

const useForField = {
  key: 'useFor', label: 'Use for', kind: 'choices', required: false, helpText: 'What Harness may use this provider for.',
  minimum: null, maximum: null, maximumLength: null, projectionName: 'useFor',
  options: [{ value: 'conversations', label: 'Conversations' }, { value: 'embeddings', label: 'Embeddings' }, { value: 'reranking', label: 'Reranking' }],
}
const purposeModelField = (key: 'embeddingModel' | 'rerankingModel') => ({ key, label: key, kind: 'string', required: false, helpText: null,
  minimum: null, maximum: null, maximumLength: 500, projectionName: key, options: null })
const allPurposes = ['chat', 'skillLearning', 'compaction', 'memoryCurator', 'feedbackCuration', 'embedding', 'reranking']
const useForPlugins = decodeProviderPlugins([{
  type: 'tensorfold', displayName: 'TensorFold', capabilities: 0, capabilityNames: ['health', 'modelCatalog'], supportedPurposes: allPurposes,
  configurationFields: [{ ...httpConfigurationFields[0], options: null }, useForField, purposeModelField('embeddingModel'), purposeModelField('rerankingModel')],
}, {
  type: 'automatic1111', displayName: 'A1111', capabilities: 0, capabilityNames: ['health'],
  supportedPurposes: ['imageGeneration'], configurationFields: [{ ...httpConfigurationFields[0], options: null }],
}])
const [tensorFold, a1111] = useForPlugins
const base = { baseUrl: 'http://models.invalid/' }
/** A stored TensorFold provider used for the given purposes, the main model "chat". */
const usedFor = (useFor: string[], overrides: Record<string, unknown> = {}, models: Record<string, string> = {}) => decodeProviderRecords([rawProvider({
  type: 'tensorfold', model: 'chat', useFor, baseUrl: base.baseUrl, configuration: { ...base, useFor, ...models }, ...overrides })], useForPlugins)[0]!

test('a provider serves exactly what its Use for includes, in any combination; a type without the setting is unrestricted', () => {
  const conversation = ['chat', 'compaction', 'memoryCurator', 'skillLearning', 'feedbackCuration'] as const
  for (const useFor of [['conversations'], ['embeddings'], ['reranking'], ['conversations', 'embeddings'], ['embeddings', 'reranking'], ['conversations', 'embeddings', 'reranking']] as const) {
    for (const purpose of conversation) assert.equal(providerSupportsPurpose(tensorFold, purpose, useFor), (useFor as readonly string[]).includes('conversations'), `${purpose} ${useFor}`)
    assert.equal(providerSupportsPurpose(tensorFold, 'embedding', useFor), (useFor as readonly string[]).includes('embeddings'))
    assert.equal(providerSupportsPurpose(tensorFold, 'reranking', useFor), (useFor as readonly string[]).includes('reranking'))
    // Only a provider that takes chat prompts reports prompt-template compatibility.
    assert.equal(providerServesConversations(useFor), (useFor as readonly string[]).includes('conversations'))
  }
  assert.equal(providerServesConversations(null), true)
  // The setting never adds what the type lacks.
  assert.equal(providerSupportsPurpose(a1111, 'embedding', null), false)
  assert.equal(providerSupportsPurpose(a1111, 'imageGeneration', null), true)
  assert.equal(providerSupportsPurpose(tensorFold, 'imageGeneration', ['conversations']), false)
  assert.equal(providerSupportsPurpose(undefined, 'chat', ['conversations']), false)
})

test('Use for decodes with its three choices, only on a type that serves all three', () => {
  const field = tensorFold!.configurationFields.find((item) => item.key === 'useFor')
  assert.deepEqual(field?.options?.map((option) => option.label), ['Conversations', 'Embeddings', 'Reranking'])
  const descriptor = (configurationField: Record<string, unknown>, supportedPurposes = allPurposes) => [{
    type: 'custom', displayName: 'Custom', capabilities: 0, capabilityNames: [], supportedPurposes, configurationFields: [configurationField],
  }]
  assert.equal(decodeProviderPlugins(descriptor(useForField))[0].configurationFields[0].kind, 'choices')
  for (const options of [null, [], [useForField.options[0], useForField.options[0]]])
    assert.throws(() => decodeProviderPlugins(descriptor({ ...useForField, options })), /choices are invalid/)
  assert.throws(() => decodeProviderPlugins(descriptor({ ...useForField, options: useForField.options.slice(0, 2) })), /bounds are invalid/)
  assert.throws(() => decodeProviderPlugins(descriptor({ ...useForField, kind: 'string', options: null })), /bounds are invalid/)
  assert.throws(() => decodeProviderPlugins(descriptor({ ...useForField, projectionName: null })), /bounds are invalid/)
  assert.throws(() => decodeProviderPlugins(descriptor({ ...httpConfigurationFields[0], options: useForField.options })), /field is invalid/)
  assert.throws(() => decodeProviderPlugins(descriptor(useForField, ['chat', 'embedding'])), /bounds are invalid/)
  assert.throws(() => decodeProviderPlugins(descriptor({ ...purposeModelField('embeddingModel'), required: true })), /bounds are invalid/)
})

test('provider records carry Use for, consistent with configuration, for shared rows in the consumer view too', () => {
  const both = usedFor(['conversations', 'embeddings'])
  assert.deepEqual(both.useFor, ['conversations', 'embeddings'])
  assert.deepEqual(both.configuration.useFor, ['conversations', 'embeddings'])
  for (const useFor of [undefined, null, [], ['chat'], ['embeddings', 'embeddings'], 'embeddings'])
    assert.throws(() => usedFor(useFor as never), /Use for (setting )?is invalid|configuration/, String(useFor))
  assert.throws(() => usedFor(['embeddings'], { useFor: ['reranking'] }), /Use for setting is invalid/)
  // A type without the setting reports null and may not claim one.
  const pictures = rawProvider({ type: 'automatic1111', isDefaultChat: false })
  assert.equal(decodeProviderRecords([pictures], useForPlugins)[0].useFor, null)
  assert.throws(() => decodeProviderRecords([{ ...pictures, useFor: ['embeddings'] }], useForPlugins), /Use for setting is invalid/)

  const visible = {
    id: 'shared', scope: 'instance', name: 'Embeddings', type: 'tensorfold', model: 'embed', requestTimeoutSeconds: 30, enabled: true,
    displayOrder: 0, embeddingDimensions: 768, configuration: null, isDefaultChat: false, isPersonalDefaultChat: false,
    isDefaultCompaction: false, isDefaultMemoryCurator: false, isDefaultEmbedding: true, isDefaultSpeechToText: false,
    isDefaultTextToSpeech: false, isDefaultImageGeneration: false, isDefaultSkillLearning: false, useFor: ['embeddings'],
  }
  const [shared] = decodeVisibleProviders([visible], useForPlugins)
  assert.deepEqual(shared.useFor, ['embeddings'])
  assert.deepEqual(shared.configuration, {})
  assert.equal(providerSupportsPurpose(tensorFold, 'chat', shared.useFor), false)
  assert.throws(() => decodeVisibleProviders([{ ...visible, useFor: null }], useForPlugins), /Use for setting is invalid/)
})

test('the form asks for a model of its own only for a chosen purpose beside another one, and sends what it shows', () => {
  assert.deepEqual(initialProviderConfiguration(tensorFold), { useFor: ['conversations'] })
  const draft = { ...makeProviderDraft(undefined, useForPlugins), name: 'Everything', model: 'chat' }
  const using = (useFor: string[], models: Record<string, string> = {}) => ({ ...draft, configuration: { ...base, useFor, ...models } })
  const shown = (useFor: string[], models?: Record<string, string>) => providerPurposeModelFields(tensorFold, using(useFor, models).configuration).map((field) => field.key)
  assert.deepEqual(shown(['conversations']), [])
  assert.deepEqual(shown(['embeddings']), [])
  assert.deepEqual(shown(['reranking']), [])
  assert.deepEqual(shown(['conversations', 'embeddings']), ['embeddingModel'])
  assert.deepEqual(shown(['conversations', 'embeddings', 'reranking']), ['embeddingModel', 'rerankingModel'])
  // A model that is set stays in sight, also while it is being emptied; one of a purpose no longer chosen is not kept unseen.
  assert.deepEqual(shown(['embeddings'], { embeddingModel: 'embed' }), ['embeddingModel'])
  assert.deepEqual(shown(['embeddings'], { embeddingModel: '' }), ['embeddingModel'])
  assert.deepEqual(shown(['conversations'], { embeddingModel: 'embed' }), [])
  assert.deepEqual(makeProviderRequest(using(['conversations'], { embeddingModel: 'embed' }), 0, useForPlugins).configuration, { ...base, useFor: ['conversations'] })
  assert.deepEqual(makeProviderRequest(using(['conversations', 'embeddings', 'reranking'], { embeddingModel: ' embed ', rerankingModel: ' ' }), 0, useForPlugins).configuration,
    { ...base, useFor: ['conversations', 'embeddings', 'reranking'], embeddingModel: 'embed' })
  assert.deepEqual(validateDraft(using(['embeddings', 'reranking']), useForPlugins), {})
  assert.deepEqual(validateDraft(using([]), useForPlugins).configuration, { useFor: 'Choose at least one.' })
  // Neither is among the ordinary fields: they follow the main model.
  const groups = providerFormFieldGroups(tensorFold)
  assert.deepEqual([groups.primary.map((field) => field.key), groups.advanced], [['baseUrl', 'useFor'], []])
  // Editing starts from the saved choice, and saving it unchanged sends the same.
  const saved = usedFor(['conversations', 'reranking'], {}, { rerankingModel: 'score' })
  assert.deepEqual(makeProviderRequest(makeProviderDraft(saved, useForPlugins), 0, useForPlugins).configuration, saved.configuration)
  assert.deepEqual(['chat', 'embedding', 'reranking'].map((purpose) => providerModelFor(saved, tensorFold, purpose as never)), ['chat', 'chat', 'score'])
})

test('Settings says what the server really does for each purpose, and which dimensions were found', () => {
  const status = (purposes: unknown[]) => decodeRegistryProviderStatus({ providerId: 'provider-1', status: 'reachable', metadata: null, purposes }, 'provider-1')
  const check = (purpose: string, state: string, detail: string | null = null, dimensions: number | null = null) => ({ purpose, model: 'm', status: state, detail, dimensions })
  const all = usedFor(['conversations', 'embeddings', 'reranking'])
  assert.deepEqual(providerPurposeNotes(all, status([check('embedding', 'ready', null, 1024), check('reranking', 'ready')])).map((note) => [note.text, note.problem]),
    [['Embeddings: 1,024 dimensions, found automatically', false], ['Reranking: works', false]])
  assert.deepEqual(providerPurposeNotes(all, status([check('embedding', 'refused', 'No such route.'), check('reranking', 'unavailable', 'Still loading.')])).map((note) => [note.text, note.detail, note.problem]),
    [['Embeddings do not work', 'No such route.', true], ['Reranking could not be checked', 'Still loading.', true]])
  // Not asked, or not answering: what was found before stays known, and an unknown number says when it will be.
  assert.deepEqual(providerPurposeNotes(usedFor(['embeddings'], { embeddingDimensions: 768 }), null).map((note) => note.text), ['Embeddings: 768 dimensions, found automatically'])
  assert.match(providerPurposeNotes(all, null)[0]!.text, /not known yet/)
  assert.deepEqual(providerPurposeNotes(usedFor(['conversations']), status([])), [])
  assert.deepEqual(decodeRegistryProviderStatus({ providerId: 'p', status: 'reachable', metadata: null }, 'p').purposes, [])
  for (const bad of [check('chat', 'ready'), check('embedding', 'broken'), check('embedding', 'ready', null, 0)])
    assert.throws(() => status([bad]), /invalid response/)

  const swapped = { embeddingDimensions: 1024, embeddingPreviousDimensions: 768, embeddingSpaceChangedAt: '2026-12-31T10:00:00Z' }
  assert.equal(providerEmbeddingChange(all), null)
  assert.match(providerEmbeddingChange(usedFor(['embeddings'], swapped))!, /\(768 dimensions before, 1,024 now\)\.$/)
  assert.match(providerEmbeddingChange(usedFor(['embeddings'], { ...swapped, isDefaultEmbedding: true }))!, /makes the ones for memory search again/)
  assert.throws(() => usedFor(['embeddings'], { embeddingSpaceChangedAt: 'yesterday' }), /state is invalid/)
})

test('the form says before saving when memory search would get other vectors', () => {
  const warns = (saved: ReturnType<typeof usedFor>, change: Record<string, unknown> = {}, configuration: Record<string, string> = {}) => {
    const draft = makeProviderDraft(saved, useForPlugins)
    return providerEmbeddingRebuild({ ...draft, ...change, configuration: { ...draft.configuration, ...configuration } }, saved, tensorFold)
  }
  const both = usedFor(['conversations', 'embeddings'], { isDefaultEmbedding: true })
  assert.equal(warns(both), null)
  // Without a model of its own, Embeddings follows the main one; naming the old one keeps the vectors.
  assert.match(warns(both, { model: 'next' })!, /again with “next”.*set embeddingModel to “chat”/)
  assert.equal(warns(both, { model: 'next' }, { embeddingModel: ' chat ' }), null)
  const own = usedFor(['conversations', 'embeddings'], { isDefaultEmbedding: true }, { embeddingModel: 'embed' })
  assert.equal(warns(own, { model: 'next' }), null)
  assert.match(warns(own, {}, { embeddingModel: '' })!, /again with “chat”.*to “embed”/)
  assert.match(warns(usedFor(['embeddings'], { isDefaultEmbedding: true }), { model: 'next' })!, /set Model to “chat”/)
  assert.match(warns(both, {}, { baseUrl: 'http://192.0.2.9:8080' })!, /from the new address/)
  assert.equal(warns(both, {}, { baseUrl: 'http://models.invalid' }), null)
  // Nothing is made again for a provider that memory search does not use, and an unfinished form says nothing yet.
  assert.equal(warns(usedFor(['conversations', 'embeddings']), { model: 'next' }), null)
  assert.equal(warns(both, { model: '' }), null)
})

test('music and sound-effect generation are separate default roles with fixed server models', () => {
  const audioPlugins = decodeProviderPlugins([
    { type: 'stable-audio-music', displayName: 'Stable Audio music (Gradio)', capabilities: 0, capabilityNames: ['health'],
      supportedPurposes: ['musicGeneration', 'soundEffectGeneration'], configurationFields: [httpConfigurationFields[0]] },
    { type: 'stable-audio-sound-effects', displayName: 'Stable Audio sound effects (Gradio)', capabilities: 0, capabilityNames: ['health'],
      supportedPurposes: ['soundEffectGeneration'], configurationFields: [httpConfigurationFields[0]] },
  ])
  assert.equal(providerSupportsPurpose(audioPlugins[0], 'musicGeneration', null), true)
  assert.equal(providerSupportsPurpose(audioPlugins[0], 'soundEffectGeneration', null), true)
  assert.equal(providerSupportsPurpose(audioPlugins[1], 'musicGeneration', null), false)
  assert.equal(providerSupportsPurpose(audioPlugins[1], 'chat', null), false)
  const [music, effects] = decodeProviderRecords([
    rawProvider({ type: 'stable-audio-music', isDefaultChat: false, isDefaultMusicGeneration: true }),
    rawProvider({ id: 'provider-2', type: 'stable-audio-sound-effects', isDefaultChat: false, isDefaultSoundEffectGeneration: true }),
  ], audioPlugins)
  assert.equal(music.isDefaultMusicGeneration, true)
  assert.equal(music.isDefaultSoundEffectGeneration, false)
  assert.equal(effects.isDefaultSoundEffectGeneration, true)
  // Older responses without the flags read as not a default; malformed flags are refused.
  assert.equal(decodeProviders([rawProvider()])[0].isDefaultMusicGeneration, false)
  assert.throws(() => decodeProviders([rawProvider({ isDefaultSoundEffectGeneration: 1 })]), /state is invalid/)
  const draft = { ...makeProviderDraft(undefined, audioPlugins), name: 'GB10 music', configuration: { baseUrl: 'http://192.168.1.50:7862/' } }
  assert.equal(draft.model, 'stable-audio-3-medium')
  assert.deepEqual(validateDraft(draft, audioPlugins), {})
  assert.equal(makeProviderRequest({ ...draft, model: 'typed' }, 0, audioPlugins).model, 'stable-audio-3-medium')
  assert.equal(providerModelValue('stable-audio-sound-effects', ''), 'stable-audio-3-small-sfx')
  assert.equal(defaultProviderPath('music-generation', 'p 1'), '/api/providers/default-music-generation/p%201')
  assert.equal(defaultProviderPath('sound-effect-generation'), '/api/providers/default-sound-effect-generation')
})

test('reranking is its own default role, beside the others on one provider', () => {
  const everything = usedFor(['conversations', 'embeddings', 'reranking'], { isDefaultEmbedding: true, isDefaultReranking: true })
  assert.deepEqual(providerDefaultRoleBadges(everything), ['Chat default', 'Embedding default', 'Reranking default'])
  // Older responses without the flag read as not a default; a malformed flag is refused.
  assert.equal(decodeProviders([rawProvider()])[0].isDefaultReranking, false)
  assert.throws(() => decodeProviders([rawProvider({ isDefaultReranking: 'yes' })]), /state is invalid/)
  assert.equal(defaultProviderPath('reranking', 'p 1'), '/api/providers/default-reranking/p%201')
  assert.equal(defaultProviderPath('reranking'), '/api/providers/default-reranking')
})

test('feedback curation is an instance role for conversation providers, with its route and an outside-network flag', () => {
  assert.equal(defaultProviderPath('feedback-curation', 'p-1'), '/api/providers/default-feedback-curation/p-1')
  assert.equal(defaultProviderPath('feedback-curation'), '/api/providers/default-feedback-curation')
  const [record] = decodeProviders([rawProvider({ isDefaultFeedbackCuration: true, leavesNetwork: true })])
  assert.equal(record.isDefaultFeedbackCuration, true)
  assert.equal(record.leavesNetwork, true)
  // Older responses read as neither; malformed flags are refused.
  assert.deepEqual([decodeProviders([rawProvider()])[0].isDefaultFeedbackCuration, decodeProviders([rawProvider()])[0].leavesNetwork], [false, false])
  assert.throws(() => decodeProviders([rawProvider({ leavesNetwork: 'yes' })]), /state is invalid/)
  assert.throws(() => decodeProviders([rawProvider({ isDefaultFeedbackCuration: 1 })]), /state is invalid/)
})

test('default-role badges name every role a provider holds with one wording, speech included', () => {
  const record = (flags: Partial<ProviderRecord>) => ({ ...flags }) as ProviderRecord
  // Speech defaults had no badge in the provider rail, so nothing showed which provider transcribes or speaks.
  assert.deepEqual(providerDefaultRoleBadges(record({ isDefaultSpeechToText: true, isDefaultTextToSpeech: true })),
    ['Speech-to-text default', 'Text-to-speech default'])
  assert.deepEqual(providerDefaultRoleBadges(record({ isDefaultSkillLearning: true, isDefaultChat: true, isDefaultMemoryCurator: true })),
    ['Chat default', 'Memory curator default', 'Skill learning'])
  assert.deepEqual(providerDefaultRoleBadges(record({})), [])
  // Every default flag of a record has exactly one role, and every role a distinct route and server name.
  assert.equal(new Set(providerDefaultRoles.map((role) => role.flag)).size, 12)
  assert.equal(new Set(providerDefaultRoles.map((role) => defaultProviderPath(role.role))).size, 12)
  assert.equal(providerDefaultRoleServerName('sound-effect-generation'), 'sound_effect_generation')
  assert.equal(providerDefaultRoleServerName('chat'), 'chat')
  // Embedding is the one role the server cannot clear.
  assert.deepEqual(providerDefaultRoles.filter((role) => !role.clearable).map((role) => role.role), ['embedding'])
})

test('a provider is offered for a role only when enabled and serving its purpose', () => {
  const llama = plugins.find((plugin) => plugin.type === 'llama.cpp')!
  const role = (name: string) => providerDefaultRoles.find((definition) => definition.role === name)!
  const record = (values: Partial<ProviderRecord>) => ({ enabled: true, useFor: null, embeddingDimensions: null, ...values }) as ProviderRecord
  assert.equal(isEnabledChatProvider(record({ type: llama.type }), plugins), true)
  assert.equal(isEnabledChatProvider(record({ type: llama.type, enabled: false }), plugins), false)
  assert.equal(isEnabledChatProvider(record({ type: llama.type, useFor: ['embeddings'] }), plugins), false)
  assert.equal(isEnabledChatProvider(record({ type: llama.type }), []), false)
  assert.equal(providerEligibleForRole(record({}), llama, role('chat')), true)
  assert.equal(providerEligibleForRole(record({ enabled: false }), llama, role('chat')), false)
  assert.equal(providerEligibleForRole(record({}), llama, role('speech-to-text')), false)
  // Nobody has to find out the dimensions first: the server is asked when the default is set.
  assert.equal(providerEligibleForRole(record({}), llama, role('embedding')), true)
  assert.equal(providerEligibleForRole(record({}), undefined, role('chat')), false)
})

test('the form shows required and projected fields first and the optional rest as advanced', () => {
  const field = (key: string, extra: object = {}) => ({ key, label: key, kind: 'string', required: false, helpText: null, minimum: null,
    maximum: null, maximumLength: 64, projectionName: null, ...extra })
  const [plugin] = decodeProviderPlugins([{ type: 'grouped', displayName: 'Grouped', capabilities: 0, capabilityNames: ['modelCatalog'],
    supportedPurposes: ['chat'], configurationFields: [
      field('thinkingKeyword'),
      { ...httpConfigurationFields[0] },
      field('defaultVoice', { required: true }),
      field('flag', { kind: 'boolean', maximumLength: null }),
    ] }])
  const groups = providerFormFieldGroups(plugin)
  assert.deepEqual(groups.primary.map((item) => item.key), ['baseUrl', 'defaultVoice'])
  assert.deepEqual(groups.advanced.map((item) => item.key), ['thinkingKeyword', 'flag'])
  assert.deepEqual(providerFormFieldGroups(undefined), { primary: [], advanced: [] })
  // Model discovery is offered only where the type lists models.
  assert.equal(providerSupports(plugin, 'modelCatalog'), true)
  assert.equal(providerSupports(plugins.find((item) => item.type === 'codex'), 'modelCatalog'), false)
})

test('live status is said in words and gives the reason an incompatible template has', () => {
  const metadata = (context: number | null, compatibility: string, detail: string | null = null) => ({
    capability: { status: context === null ? 'unavailable' : 'available', contextMaximum: context }, compatibility: { status: compatibility, detail } })
  assert.deepEqual(registryProviderStatusText({ providerId: 'p', status: 'reachable', metadata: metadata(131072, 'compatible') }, true),
    { summary: 'Reachable · context window 131,072 tokens · prompt template compatible', detail: null })
  // The reason was decoded and then dropped: the page said only "compatibility incompatible".
  assert.deepEqual(registryProviderStatusText({ providerId: 'p', status: 'reachable', metadata: metadata(null, 'incompatible', 'The template has no tool role.') }, true),
    { summary: 'Reachable · context window unknown · prompt template incompatible', detail: 'The template has no tool role.' })
  // An Embeddings or Reranking provider takes no chat prompts, so its template is not mentioned.
  assert.deepEqual(registryProviderStatusText({ providerId: 'p', status: 'reachable', metadata: metadata(2048, 'unavailable', 'Not probed.') }, false),
    { summary: 'Reachable · context window 2,048 tokens', detail: null })
  assert.deepEqual(registryProviderStatusText({ providerId: 'p', status: 'unavailable', metadata: null }, true), { summary: 'Not reachable', detail: null })
  // The server's reason a provider cannot be reached is shown, and is read only as one bounded line.
  const down = decodeRegistryProviderStatus({ providerId: 'p', status: 'unavailable', detail: 'Connection refused. Check that the server is running.', metadata: null }, 'p')
  assert.deepEqual(registryProviderStatusText(down, true), { summary: 'Not reachable', detail: 'Connection refused. Check that the server is running.' })
  assert.equal(decodeRegistryProviderStatus({ providerId: 'p', status: 'reachable', metadata: null }, 'p').detail, null)
  for (const bad of ['', 'two\nlines', 'x'.repeat(501), 7])
    assert.throws(() => decodeRegistryProviderStatus({ providerId: 'p', status: 'unavailable', detail: bad, metadata: null }, 'p'), /invalid response/)
})

test('a new conversation provider starts at the 900 s timeout, any other type at 120 s', () => {
  const byType = (type: string) => plugins.find((plugin) => plugin.type === type)
  assert.equal(defaultProviderTimeoutSeconds(byType('llama.cpp')), '900')
  assert.equal(defaultProviderTimeoutSeconds(byType('tensorfold')), '900')
  assert.equal(defaultProviderTimeoutSeconds(undefined), '120')
  const [speech] = decodeProviderPlugins([{ type: 'speech', displayName: 'Speech', capabilities: 0, capabilityNames: [], supportedPurposes: ['speechToText'], configurationFields: [] }])
  assert.equal(defaultProviderTimeoutSeconds(speech), '120')
  // The Add provider form opens on the first type, a conversation type here.
  assert.equal(makeProviderDraft(undefined, plugins).requestTimeoutSeconds, '900')
})

test('the shell status describes a registered provider by its id, not by the type it reports', async () => {
  const { statusDescribesProvider } = await import('./providerRegistry.ts')
  const status = decodeProviderStatus({ ...globalStatus, providerId: 'p-1' })
  // The provider's name never equals the reported type, which is what the old comparison used.
  assert.equal(statusDescribesProvider(status, { id: 'p-1', model: 'model.gguf' }), true)
  assert.equal(statusDescribesProvider(status, { id: 'p-2', model: 'model.gguf' }), false)
  assert.equal(statusDescribesProvider(status, { id: 'p-1', model: 'other.gguf' }), false)
  assert.equal(statusDescribesProvider(decodeProviderStatus(globalStatus), { id: 'p-1', model: 'model.gguf' }), false)
  assert.equal(statusDescribesProvider(null, { id: 'p-1', model: 'model.gguf' }), false)
  assert.equal(statusDescribesProvider(status, null), false)
})

test('the status menu names the default provider, not its type', async () => {
  const { providerStatusName } = await import('./providerRegistry.ts')
  const status = decodeProviderStatus({ ...globalStatus, providerId: 'p-1' })
  assert.equal(providerStatusName(status, [{ id: 'p-2', name: 'Other' }, { id: 'p-1', name: 'GB10 gemma' }]), 'GB10 gemma')
  // Not in the list (not read yet) or no id: the reported type, as before.
  assert.equal(providerStatusName(status, []), status.provider)
  assert.equal(providerStatusName(decodeProviderStatus(globalStatus), [{ id: 'p-1', name: 'GB10 gemma' }]), status.provider)
})

test('role pickers distinguish fallback, no provider and migration blocks', () => {
  const empty = (role: string, unavailable: string[] = []) =>
    defaultRoleEmptyState(providerDefaultRoles.find(item => item.role === role)!, unavailable)
  assert.equal(empty('compaction').label, 'Use shared chat default')
  assert.equal(empty('memory-curator').label, 'Use compaction default')
  assert.equal(empty('sound-effect-generation').label, 'Use music default if supported')
  assert.equal(empty('speech-to-text').label, 'None')
  assert.equal(empty('compaction', ['compaction']).label, 'Unavailable')
  assert.match(empty('memory-curator', ['compaction']).note, /Compaction is unavailable/)
  assert.equal(empty('memory-curator', ['compaction']).blocked, false)
  assert.equal(empty('memory-curator', ['memory_curator']).blocked, true)
  assert.doesNotMatch(empty('sound-effect-generation').cleared, /no provider/)
})
