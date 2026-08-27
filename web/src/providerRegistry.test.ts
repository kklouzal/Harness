import assert from 'node:assert/strict'
import test from 'node:test'
import {
  defaultMemoryCuratorProviderPath,
  decodeProviderPlugins,
  decodeProviders,
  providerCapabilities,
  providerDraft,
  providerRequest,
  providerSupports,
  providerSupportsPurpose,
  providerStatusRequestIsCurrent,
  reorderedProviderIds,
  validateProviderDraft,
} from './providerRegistry.ts'

test('provider plugin descriptors drive dynamic provider validation and capabilities', () => {
  const plugins = decodeProviderPlugins([{
    type: 'custom',
    displayName: 'Custom',
    capabilities: providerCapabilities.chat | providerCapabilities.health,
    requiresBaseUrl: false,
    supportsEmbeddingDimensions: false,
  }])
  assert.equal(providerSupports(plugins[0], providerCapabilities.health), true)
  assert.equal(providerSupports(plugins[0], providerCapabilities.embeddings), false)
  assert.equal(providerSupportsPurpose(plugins[0], 'chat'), false)
  assert.equal(decodeProviders([rawProvider({
    type: 'custom',
    baseUrl: null,
    embeddingDimensions: null,
  })], plugins)[0].type, 'custom')
})

test('provider workflow eligibility mirrors the server capability contract', () => {
  const descriptor = (capabilities: number) => ({
    type: 'custom', displayName: 'Custom', capabilities,
    requiresBaseUrl: false, supportsEmbeddingDimensions: false,
  })
  assert.equal(providerSupportsPurpose(descriptor(
    providerCapabilities.chat | providerCapabilities.tools |
      providerCapabilities.deferredToolExecution | providerCapabilities.promptMetrics,
  ), 'chat'), true)
  assert.equal(providerSupportsPurpose(descriptor(
    providerCapabilities.chat | providerCapabilities.tools |
      providerCapabilities.inlineToolExecution,
  ), 'chat'), true)
  assert.equal(providerSupportsPurpose(descriptor(providerCapabilities.textCompletion), 'compaction'), false)
  assert.equal(providerSupportsPurpose(descriptor(
    providerCapabilities.textCompletion | providerCapabilities.promptMetrics,
  ), 'compaction'), true)
  assert.equal(providerSupportsPurpose(descriptor(providerCapabilities.textCompletion), 'memoryCurator'), true)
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

test('provider decoding accepts nullable local Codex records', () => {
  const [provider] = decodeProviders([rawProvider({
    type: 'codex',
    baseUrl: null,
    model: 'gpt-5.6-codex',
    embeddingDimensions: null,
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
  assert.throws(() => decodeProviders([rawProvider({ requestTimeoutSeconds: 601 })]), /timeout is invalid/)
  assert.throws(() => decodeProviders([rawProvider({ type: 'codex', baseUrl: 'https://invalid.example/' })]), /base URL is invalid/)
  assert.throws(() => decodeProviders([rawProvider({ type: 'codex', baseUrl: null, embeddingDimensions: 3 })]), /embedding dimensions are invalid/)
  assert.throws(() => decodeProviders([rawProvider({ type: 'vllm', baseUrl: null })]), /base URL is invalid/)
  assert.throws(() => decodeProviders([rawProvider({ name: ` ${'x'.repeat(2)}` })]), /name is invalid/)
  assert.throws(() => decodeProviders([rawProvider({ model: 'x'.repeat(501) })]), /model is invalid/)
  assert.throws(() => decodeProviders([rawProvider({ baseUrl: 'https://user@host/' })]), /base URL is invalid/)
  assert.throws(() => decodeProviders([rawProvider(), rawProvider()]), /duplicate IDs/)
})

test('provider decoding retains the memory-curator default flag', () => {
  const [provider] = decodeProviders([rawProvider({ isDefaultMemoryCurator: true })])
  assert.equal(provider.isDefaultMemoryCurator, true)
})

test('memory-curator default actions use the provider registry API routes', () => {
  assert.equal(defaultMemoryCuratorProviderPath('provider-1'), '/api/providers/default-memory-curator/provider-1')
  assert.equal(defaultMemoryCuratorProviderPath(), '/api/providers/default-memory-curator')
})

test('provider validation mirrors registry input bounds', () => {
  const valid = providerDraft()
  Object.assign(valid, {
    name: ' Local provider ',
    baseUrl: 'https://provider.invalid/api',
    model: ' local-model ',
    requestTimeoutSeconds: '31',
  })
  assert.deepEqual(validateProviderDraft(valid), {})
  assert.deepEqual(providerRequest(valid, 2), {
    name: 'Local provider',
    type: 'llama.cpp',
    baseUrl: 'https://provider.invalid/api',
    model: 'local-model',
    requestTimeoutSeconds: 31,
    enabled: true,
    displayOrder: 2,
  })

  assert.ok(validateProviderDraft({ ...valid, name: ' ', model: '', baseUrl: 'ftp://host', requestTimeoutSeconds: '0' }).name)
  assert.ok(validateProviderDraft({ ...valid, baseUrl: 'https://user@host/path' }).baseUrl)
  assert.ok(validateProviderDraft({ ...valid, baseUrl: 'https://host/path?secret=yes' }).baseUrl)
  assert.ok(validateProviderDraft({ ...valid, baseUrl: `https://host/${'x'.repeat(2000)}` }).baseUrl)
})

test('provider validation and requests preserve a selected vLLM type', () => {
  const draft = {
    ...providerDraft(),
    name: 'Local vLLM',
    type: 'vllm' as const,
    baseUrl: 'http://provider.invalid/v1',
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
    baseUrl: null,
    model: 'gpt-5.6-codex',
    requestTimeoutSeconds: 120,
    enabled: true,
    displayOrder: 1,
  })

  assert.match(validateProviderDraft({ ...draft, baseUrl: 'https://invalid.example/' }).baseUrl ?? '', /local app-server/)
  assert.match(validateProviderDraft({ ...draft, embeddingDimensions: '768' }).embeddingDimensions ?? '', /does not support/)
})

test('HTTP provider drafts retain URL validation and embedding request fields', () => {
  const draft = {
    ...providerDraft(),
    name: 'HTTP embeddings',
    type: 'llama.cpp' as const,
    baseUrl: 'https://provider.invalid/v1',
    model: 'embedding-model',
    embeddingDimensions: '768',
  }
  assert.deepEqual(validateProviderDraft(draft), {})
  assert.equal(providerRequest(draft, 0).baseUrl, 'https://provider.invalid/v1')
  assert.equal(providerRequest(draft, 0).embeddingDimensions, 768)
  assert.ok(validateProviderDraft({ ...draft, baseUrl: '' }).baseUrl)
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
