import assert from 'node:assert/strict'
import test from 'node:test'
import {
  decodeProviderModelCatalog,
  deriveProviderSelection,
  providerModelLabel,
  providerSelectionRequest,
  providerSelectionRequestIsCurrent,
  selectionForModel,
} from './providerSelection.ts'

const rawModel = (overrides: Record<string, unknown> = {}) => ({
  id: 'model-a',
  name: 'model-a-name',
  displayName: 'Model A',
  description: 'Model A description',
  contextMaximum: null,
  supportedReasoningEfforts: ['low', 'high'],
  defaultReasoningEffort: 'high',
  inputModalities: ['text'],
  isDefault: true,
  ...overrides,
})

const rawCatalog = (overrides: Record<string, unknown> = {}) => ({
  providerId: 'provider-a',
  providerType: 'codex',
  availability: 'available',
  error: null,
  models: [rawModel(), rawModel({ id: 'model-b', displayName: null, isDefault: false })],
  ...overrides,
})

test('model catalog decoding retains advertised model and reasoning metadata', () => {
  const catalog = decodeProviderModelCatalog(rawCatalog())
  assert.equal(catalog.providerId, 'provider-a')
  assert.deepEqual(catalog.models[0].supportedReasoningEfforts, ['low', 'high'])
  assert.equal(catalog.models[0].defaultReasoningEffort, 'high')
  assert.equal(catalog.models[0].description, 'Model A description')
  assert.equal(providerModelLabel(catalog.models[0]), 'Model A')
  assert.equal(providerModelLabel(catalog.models[1]), 'model-a-name')
})

test('model catalog decoding preserves HTTP catalogs without invented reasoning choices', () => {
  const catalog = decodeProviderModelCatalog(rawCatalog({
    providerType: 'llama.cpp',
    models: [rawModel({
      name: null,
      displayName: null,
      description: null,
      contextMaximum: 32768,
      supportedReasoningEfforts: null,
      defaultReasoningEffort: null,
      inputModalities: null,
      isDefault: null,
    })],
  }))
  assert.equal(catalog.models[0].contextMaximum, 32768)
  assert.equal(catalog.models[0].supportedReasoningEfforts, null)
})

test('TensorFold model selection preserves context and only reported reasoning and media', () => {
  const catalog = decodeProviderModelCatalog(rawCatalog({
    providerType: 'tensorfold',
    models: [rawModel({
      id: 'Qwen3.8-Flash-Next',
      name: null, displayName: null, description: null,
      contextMaximum: 262144,
      supportedReasoningEfforts: null, defaultReasoningEffort: null,
      inputModalities: ['text', 'image'], isDefault: true,
    })],
  }))
  assert.equal(catalog.providerType, 'tensorfold')
  assert.equal(catalog.models[0].contextMaximum, 262144)
  assert.deepEqual(catalog.models[0].inputModalities, ['text', 'image'])
  assert.deepEqual(deriveProviderSelection(catalog, null), {
    providerId: 'provider-a', model: 'Qwen3.8-Flash-Next', reasoningEffort: null,
  })
  assert.equal(selectionForModel(catalog, 'invented-model'), null)
})

test('model catalog decoding accepts truthful unavailable responses and rejects malformed metadata', () => {
  const unavailable = decodeProviderModelCatalog(rawCatalog({
    availability: 'unavailable',
    error: 'Provider model catalog is unavailable.',
    models: [],
  }))
  assert.equal(unavailable.availability, 'unavailable')
  assert.deepEqual(unavailable.models, [])

  assert.throws(() => decodeProviderModelCatalog(null), /invalid response/)
  assert.equal(
    decodeProviderModelCatalog(rawCatalog({ providerType: 'plugin' })).providerType,
    'plugin',
  )
  assert.throws(() => decodeProviderModelCatalog(rawCatalog({ providerType: ' plugin ' })), /type is invalid/)
  assert.throws(() => decodeProviderModelCatalog(rawCatalog({ models: [rawModel(), rawModel()] })), /model ID is invalid/)
  assert.throws(() => decodeProviderModelCatalog(rawCatalog({ models: [rawModel({ id: ' padded ' })] })), /model ID is invalid/)
  assert.throws(() => decodeProviderModelCatalog(rawCatalog({ models: [
    rawModel(), rawModel({ id: 'model-b', isDefault: true }),
  ] })), /multiple default models/)
  assert.throws(() => decodeProviderModelCatalog(rawCatalog({ models: [rawModel({
    supportedReasoningEfforts: ['low', 'low'],
  })] })), /reasoning efforts is invalid/)
  assert.throws(() => decodeProviderModelCatalog(rawCatalog({ models: [rawModel({
    description: 'x'.repeat(10_001),
  })] })), /description is invalid/)
  assert.throws(() => decodeProviderModelCatalog(rawCatalog({ models: [rawModel({ defaultReasoningEffort: 'medium' })] })), /not supported/)
  assert.throws(() => decodeProviderModelCatalog(rawCatalog({ availability: 'unavailable' })), /contains models/)
})

test('provider changes preserve a still-valid persisted selection, else use catalog default then first model', () => {
  const catalog = decodeProviderModelCatalog(rawCatalog())
  assert.deepEqual(deriveProviderSelection(catalog, {
    providerId: 'old-provider',
    model: 'model-b',
    reasoningEffort: 'low',
  }), {
    providerId: 'provider-a',
    model: 'model-b',
    reasoningEffort: 'low',
  })
  assert.deepEqual(deriveProviderSelection(catalog, {
    providerId: 'old-provider',
    model: 'missing',
    reasoningEffort: 'low',
  }), {
    providerId: 'provider-a',
    model: 'model-a',
    reasoningEffort: 'high',
  })

  const withoutDefault = decodeProviderModelCatalog(rawCatalog({
    models: [rawModel({ id: 'first', isDefault: false }), rawModel({ id: 'second', isDefault: false })],
  }))
  assert.equal(deriveProviderSelection(withoutDefault, null)?.model, 'first')
})

test('unavailable and empty catalogs produce no selectable fallback', () => {
  assert.equal(deriveProviderSelection(decodeProviderModelCatalog(rawCatalog({
    availability: 'unavailable', error: 'Unavailable.', models: [],
  })), null), null)
  assert.equal(deriveProviderSelection(decodeProviderModelCatalog(rawCatalog({ models: [] })), null), null)
})

test('model changes use only the advertised default reasoning effort', () => {
  const catalog = decodeProviderModelCatalog(rawCatalog({
    models: [
      rawModel({ id: 'reasoning', defaultReasoningEffort: 'low' }),
      rawModel({
        id: 'plain',
        supportedReasoningEfforts: null,
        defaultReasoningEffort: null,
        isDefault: false,
      }),
    ],
  }))
  assert.deepEqual(selectionForModel(catalog, 'reasoning'), {
    providerId: 'provider-a', model: 'reasoning', reasoningEffort: 'low',
  })
  assert.deepEqual(selectionForModel(catalog, 'plain'), {
    providerId: 'provider-a', model: 'plain', reasoningEffort: null,
  })
  assert.equal(selectionForModel(catalog, 'invented'), null)
})

test('provider-selection request shape includes atomic nullable reasoning selection', () => {
  assert.deepEqual(providerSelectionRequest({
    providerId: 'provider-a', model: 'model-a', reasoningEffort: null,
  }), {
    providerId: 'provider-a', model: 'model-a', reasoningEffort: null,
  })
})

test('stale provider catalog and mutation responses are rejected after rapid selection changes', () => {
  const oldRequest = { generation: 2, conversationId: 'conversation-a', providerId: 'provider-a' }
  const currentRequest = { generation: 3, conversationId: 'conversation-b', providerId: 'provider-b' }
  assert.equal(providerSelectionRequestIsCurrent(currentRequest, currentRequest, 'conversation-b'), true)
  assert.equal(providerSelectionRequestIsCurrent(oldRequest, currentRequest, 'conversation-b'), false)
  assert.equal(providerSelectionRequestIsCurrent(currentRequest, currentRequest, 'conversation-a'), false)
  assert.equal(providerSelectionRequestIsCurrent(currentRequest, null, 'conversation-b'), false)
})

test('model catalog text uses the server trim definition', () => {
  // ProviderContracts.ValidText compares against .NET Trim(), which keeps U+FEFF.
  const catalog = decodeProviderModelCatalog(rawCatalog({ models: [rawModel({ id: '﻿model-a', displayName: 'Model A﻿' })] }))
  assert.equal(catalog.models[0].id, '﻿model-a')
  assert.throws(() => decodeProviderModelCatalog(rawCatalog({ models: [rawModel({ id: 'model-a\u0085' })] })), /model ID is invalid/)
  assert.throws(() => decodeProviderModelCatalog(rawCatalog({ models: [rawModel({ displayName: ' Model A' })] })), /display name is invalid/)
})
