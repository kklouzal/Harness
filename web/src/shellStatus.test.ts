import assert from 'node:assert/strict'
import test from 'node:test'
import type { ProviderRuntime } from './appTypes.ts'
import { compactModelName, providerRuntimeRows, shellHealthLabel } from './shellStatus.ts'

test('compactModelName keeps the useful filename for long provider paths', () => {
  assert.equal(compactModelName('/models/gemma-4-E2B-it.gguf'), 'gemma-4-E2B-it.gguf')
  assert.equal(compactModelName('C:\\models\\local.gguf'), 'local.gguf')
  assert.equal(compactModelName('model-name'), 'model-name')
  assert.equal(compactModelName(null), 'checking')
})

test('shellHealthLabel prioritizes failures, then pending checks', () => {
  assert.equal(shellHealthLabel('ready', 'ready'), 'System ready')
  assert.equal(shellHealthLabel('checking', 'ready'), 'Checking system')
  assert.equal(shellHealthLabel('ready', 'unavailable'), 'System issue')
  assert.equal(shellHealthLabel('checking', 'unavailable'), 'System issue')
})

const runtime: ProviderRuntime = {
  status: 'available', observedAt: 'T2', serverVersion: '0.6.7', backend: 'cuda', instanceId: '3f9c2a',
  startedAt: 'T1', lanes: 4, requestsInFlight: 1, requestsRunning: 1, requestsWaiting: 0, heldForMemory: false,
  kvUsageRatio: 0.254, kvFreeTokensEstimate: 812000, prefixCacheEntries: 5, prefixCacheCapacity: 8,
  prefixCacheTokens: 412000, backgroundDeferral: '1 in flight, 1/4 lanes running, 0 waiting',
}
const time = (iso: string) => `<${iso}>`

test('provider runtime rows show identity, volatile load with its time, memory, cache and admission', () => {
  assert.deepEqual(providerRuntimeRows(runtime, time), [
    { label: 'Provider server', value: '0.6.7 · cuda · started <T1>' },
    { label: 'Provider load', value: '1/4 lanes busy · 0 waiting · as of <T2>' },
    { label: 'KV memory', value: '25% used · ~812,000 tokens free' },
    { label: 'Prefix cache', value: '5 / 8 entries · 412,000 tokens' },
    { label: 'Background work', value: 'deferred · 1 in flight, 1/4 lanes running, 0 waiting' },
  ])
  assert.deepEqual(providerRuntimeRows({ ...runtime, requestsInFlight: 0, requestsRunning: 0,
    heldForMemory: true, backgroundDeferral: null }, time).at(-1), { label: 'Background work', value: 'admitted' })
})

test('unknown runtime values are omitted and an absent view says why', () => {
  const unknown: ProviderRuntime = { ...runtime, serverVersion: null, backend: null, startedAt: null, lanes: null,
    requestsInFlight: null, requestsRunning: null, requestsWaiting: null, heldForMemory: null, kvUsageRatio: null,
    kvFreeTokensEstimate: null, prefixCacheEntries: null, prefixCacheCapacity: null, prefixCacheTokens: null,
    backgroundDeferral: null }
  assert.deepEqual(providerRuntimeRows(unknown, time), [
    { label: 'Provider server', value: 'version unknown' },
    { label: 'Provider load', value: 'as of <T2>' },
    { label: 'Background work', value: 'not load-gated' },
  ])
  assert.deepEqual(providerRuntimeRows({ ...unknown, status: 'unsupported' }, time),
    [{ label: 'Provider server', value: 'not reported by this server' }])
  assert.deepEqual(providerRuntimeRows({ ...unknown, status: 'invalid' }, time),
    [{ label: 'Provider server', value: 'statistics rejected' }])
})
