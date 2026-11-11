import assert from 'node:assert/strict'
import test from 'node:test'
import { accountProviderPaths, decodeAccountProviders } from './accountApi.ts'

const kind = (overrides: Record<string, unknown> = {}) => ({
  kind: 'codex', displayName: 'Codex',
  status: { state: 'unknown', accountType: null, displayIdentifier: null, planType: null, refreshFailed: false, verifiedAt: null },
  models: [], configurations: [], ...overrides,
})
const providers = (overrides: Record<string, unknown> = {}) => ({
  kinds: [kind()], defaultChat: { personalProviderId: null, instanceDefault: null, options: [] }, ...overrides,
})

test('account providers decode last-known state and bound the model options', () => {
  const models = Array.from({ length: 150 }, (_, index) => ({ id: `m${index}`, displayName: null }))
  const decoded = decodeAccountProviders(providers({
    kinds: [kind({
      status: { state: 'signed_in', accountType: 'chatgpt', displayIdentifier: 'me@example.test', planType: 'pro', refreshFailed: true, verifiedAt: '2026-11-05T00:00:00Z' },
      models,
      configurations: [{ id: 'c1', name: 'Mine', model: 'm1', requestTimeoutSeconds: 120, enabled: true, displayOrder: 0, isPersonalDefaultChat: true }],
    })],
    defaultChat: {
      personalProviderId: 'c1',
      instanceDefault: { id: 's1', name: 'Shared', type: 'vllm', model: 'x', scope: 'instance' },
      options: [{ id: 'c1', name: 'Mine', type: 'codex', model: 'm1', scope: 'personal' }],
    },
  }))
  assert.equal(decoded.kinds[0]!.models.length, 100)
  assert.equal(decoded.kinds[0]!.status.refreshFailed, true)
  assert.equal(decoded.defaultChat.instanceDefault!.scope, 'instance')
})

test('only the two personal kinds are accepted, and malformed state is refused', () => {
  assert.throws(() => decodeAccountProviders(providers({ kinds: [kind({ kind: 'vllm' })] })), /invalid response/)
  assert.throws(() => decodeAccountProviders(providers({ kinds: [kind({ status: { state: 'live' } })] })), /invalid response/)
  assert.throws(() => decodeAccountProviders(null), /invalid response/)
})

test('account provider routes encode their arguments', () => {
  assert.equal(accountProviderPaths.refresh('claude-code'), '/api/account/providers/claude-code/refresh')
  assert.equal(accountProviderPaths.erase('claude-code'), '/api/account/providers/claude-code/erase')
  assert.equal(accountProviderPaths.defaultChat('a/b'), '/api/providers/default-chat/a%2Fb')
  assert.equal(accountProviderPaths.defaultChat(), '/api/providers/default-chat')
})

test('a saved Chat preference that can no longer be used is reported, and absent from older servers', () => {
  const stale = { id: 'p1', name: 'Old vLLM', type: 'vllm', model: 'qwen', scope: 'instance' }
  assert.deepEqual(decodeAccountProviders(providers({ defaultChat: { personalProviderId: null, instanceDefault: null, options: [], personalUnavailable: stale } }))
    .defaultChat.personalUnavailable, stale)
  assert.equal(decodeAccountProviders(providers()).defaultChat.personalUnavailable, null)
  assert.throws(() => decodeAccountProviders(providers({ defaultChat: { personalProviderId: null, instanceDefault: null, options: [], personalUnavailable: { id: 'p1' } } })),
    /invalid response/)
})
