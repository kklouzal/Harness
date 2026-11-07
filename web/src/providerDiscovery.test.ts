import assert from 'node:assert/strict'
import test from 'node:test'
import { captureProviderDiscoverySource, providerDiscoveryRequestIsCurrent, providerDiscoverySourceMatches } from './providerDiscovery.ts'
import type { ProviderDraft } from './providerRegistry.ts'

function draft(): ProviderDraft {
  return { name: 'server', type: 'tensorfold', model: 'model', enabled: true, requestTimeoutSeconds: '60', configuration: { baseUrl: 'http://example/v1', option: false },
    credential: { kind: 'basic', action: 'replace', username: 'admin', password: 'secret', token: '', headers: [{ name: '', value: '' }] } }
}

test('discovery source is exact and owns the captured configuration', () => {
  const live = draft()
  const captured = captureProviderDiscoverySource(live)
  assert.equal(providerDiscoverySourceMatches(captured, draft()), true)
  live.configuration.option = true
  assert.equal(captured.configuration.option, false)
  for (const changed of [{ ...draft(), type: 'vllm' }, { ...draft(), model: 'manual-new-model' },
    { ...draft(), requestTimeoutSeconds: '120' }, { ...draft(), configuration: { ...draft().configuration, baseUrl: 'http://other/v1' } }])
    assert.equal(providerDiscoverySourceMatches(captured, changed), false)
})

test('a changed credential draft makes a pending discovery stale', () => {
  const live = draft()
  const captured = captureProviderDiscoverySource(live)
  live.credential.headers[0]!.value = 'typed later'
  assert.equal(captured.credential.headers[0]!.value, '', 'the capture owns its header rows')
  const credential = draft().credential
  for (const change of [{ kind: 'bearer' as const }, { action: 'remove' as const }, { username: 'other' }, { password: 'other' }, { token: 'tok' },
    { headers: [{ name: 'X-Key', value: '' }] }, { headers: [{ name: '', value: 'v' }] }, { headers: [...credential.headers, { name: '', value: '' }] }])
    assert.equal(providerDiscoverySourceMatches(captured, { ...draft(), credential: { ...credential, ...change } }), false, JSON.stringify(change))
  assert.equal(providerDiscoverySourceMatches(captured, draft()), true)
})

test('late discovery cannot overwrite a new editor, changed same-type endpoint or newer loading state', async () => {
  for (const change of ['editor', 'endpoint', 'new-request', 'abort'] as const) {
    let generation = 1
    const live = draft()
    const request = { generation, source: captureProviderDiscoverySource(live) }
    let current: typeof request | null = request
    const controller = new AbortController()
    const effects: string[] = []
    let finish!: () => void
    const pending = new Promise<void>((resolve) => { finish = resolve }).then(() => {
      if (providerDiscoveryRequestIsCurrent(request, current, generation, live, controller.signal)) effects.push('old catalog')
      throw new Error('old diagnostic')
    }).catch(() => {
      if (providerDiscoveryRequestIsCurrent(request, current, generation, live, controller.signal)) effects.push('old error')
    }).finally(() => {
      if (providerDiscoveryRequestIsCurrent(request, current, generation, live, controller.signal)) effects.push('clear new loading')
    })
    if (change === 'editor') generation++
    if (change === 'endpoint') live.configuration.baseUrl = 'http://other/v1'
    if (change === 'new-request') current = { generation, source: captureProviderDiscoverySource(live) }
    if (change === 'abort') controller.abort()
    finish()
    await pending
    assert.deepEqual(effects, [])
  }
})
