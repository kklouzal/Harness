import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { stripTypeScriptTypes } from 'node:module'
import test from 'node:test'
import { jsonRequest } from './appApi.ts'
import { readWebSearchSettings, webSearchSaveBody } from './webSearchSettings.ts'

// Execute the component's actual request/adoption code without a fake copy of
// that algorithm. This does not assert rendered browser or React lifecycle behavior.
const source = readFileSync(new URL('./WebSearchSettings.tsx', import.meta.url), 'utf8')
const begin = source.indexOf('  function adopt('), end = source.indexOf('  useEffect(', begin)
assert.ok(begin > 0 && end > begin)
const methods = source.slice(begin, end)
const keys = ['data', 'enabled', 'safeSearch', 'country', 'language', 'apiKey', 'active', 'synchronousBusy',
  'setData', 'setEnabled', 'setSafeSearch', 'setCountry', 'setLanguage', 'setApiKey', 'setBusy', 'setMessage', 'setError',
  'request', 'readWebSearchSettings', 'webSearchSaveBody', 'jsonRequest']
const create = new Function(stripTypeScriptTypes(`function create({${keys.join(',')}}) { ${methods}\nreturn { perform }; }`, { mode: 'strip' }) + '\nreturn create;')() as
  (env: Record<string, any>) => { perform(action: string): Promise<void> }
function fixture() {
  const data = { settings: { revision: '10000000-0000-0000-0000-000000000001', enabled: false, keyConfigured: true,
    safeSearch: 'moderate', country: 'US', language: 'en', countries: ['US', 'GB'], languages: ['en', 'de'] },
    availability: { state: 'configured', checkedAt: null, detail: null, retryAt: null } }
  const state: Record<string, any> = { data, enabled: false, safeSearch: 'moderate', country: 'US', language: 'en', apiKey: '', busy: false, message: null, error: null }
  const refs = { active: { current: null as AbortController | null }, synchronousBusy: { current: false } }
  const calls: Array<{ path: string; init: RequestInit; resolve(value: unknown): void; reject(error: Error): void }> = []
  const shared: Record<string, any> = { ...refs, readWebSearchSettings, webSearchSaveBody, jsonRequest,
    request: (path: string, init: RequestInit) => new Promise((resolve, reject) => calls.push({ path, init, resolve, reject })) }
  for (const key of Object.keys(state)) shared['set' + key[0]!.toUpperCase() + key.slice(1)] = (value: unknown) => { state[key] = value }
  return { state, refs, calls, render: () => create({ ...state, ...shared }), result: () => structuredClone(data) }
}

test('same-tick actions cannot overlap before disabled controls render', async () => {
  const f = fixture(); const first = f.render().perform('save'); const second = f.render().perform('test')
  assert.equal(f.calls.length, 1); f.calls[0]!.resolve(f.result()); await Promise.all([first, second])
  assert.equal(f.refs.synchronousBusy.current, false)
})
test('submitted key is cleared and is never restored from server state', async () => {
  const f = fixture(); f.state.apiKey = 'NEW_PRIVATE_KEY'
  const work = f.render().perform('save'); assert.equal(f.state.apiKey, '')
  assert.equal(JSON.parse(f.calls[0]!.init.body as string).apiKey, 'NEW_PRIVATE_KEY')
  f.calls[0]!.reject(new Error('Connection lost')); await work
  assert.equal(f.state.apiKey, ''); assert.match(f.state.error, /Reload settings/)
  assert.equal(f.state.message, null)
})
test('a successful write is adopted directly without a fallible refresh changing its success', async () => {
  const f = fixture(); const work = f.render().perform('save'); const result = f.result()
  result.settings.revision = '10000000-0000-0000-0000-000000000002'; result.settings.enabled = true
  f.calls[0]!.resolve(result); await work
  assert.equal(f.calls.length, 1); assert.equal(f.state.enabled, true)
  assert.equal(f.state.data.settings.revision, result.settings.revision); assert.match(f.state.message, /saved/)
})
test('late response after navigation cannot overwrite a newer mounted view', async () => {
  const f = fixture(); const old = f.render().perform('load')
  f.refs.active.current!.abort(); f.refs.active.current = null; f.refs.synchronousBusy.current = false
  const current = f.render().perform('load'); const result = f.result(); result.settings.country = 'GB'
  f.calls[1]!.resolve(result); await current
  f.calls[0]!.resolve(f.result()); await old
  assert.equal(f.state.country, 'GB'); assert.equal(f.state.error, null)
})
test('late failure after navigation cannot replace successful new state', async () => {
  const f = fixture(); const old = f.render().perform('load')
  f.refs.active.current!.abort(); f.refs.active.current = null; f.refs.synchronousBusy.current = false
  const current = f.render().perform('load'); f.calls[1]!.resolve(f.result()); await current
  f.calls[0]!.reject(new Error('stale failure')); await old
  assert.equal(f.state.error, null); assert.equal(f.state.busy, false)
})
test('test operation uses saved revision rather than an unsaved credential', async () => {
  const f = fixture(); f.state.apiKey = 'UNSAVED_KEY'; const work = f.render().perform('test')
  assert.equal(f.calls[0]!.path, '/api/web-search/test'); assert.equal(f.calls[0]!.init.method, 'POST')
  assert.deepEqual(JSON.parse(f.calls[0]!.init.body as string), { expectedRevision: f.state.data.settings.revision })
  f.calls[0]!.resolve(f.result()); await work
  assert.equal(f.state.apiKey, 'UNSAVED_KEY')
})

test('a failed explicit test does not retain a misleading previous success status', async () => {
  const f = fixture(); f.state.data.availability = { state: 'available', checkedAt: '2026-09-13T00:00:00Z', detail: 'Previous success', retryAt: null }
  const work = f.render().perform('test'); f.calls[0]!.reject(new Error('Credential rejected')); await work
  assert.equal(f.state.data.availability.state, 'test_unconfirmed')
  assert.equal(f.state.data.availability.checkedAt, null)
  assert.equal(f.state.data.settings.keyConfigured, true)
  assert.match(f.state.error, /Credential rejected/)
})

for (const scenario of ['different revision', 'configured only', 'failed status', 'missing receipt time']) {
  test(`a test reply without confirmed matching success cannot produce a success message: ${scenario}`, async () => {
    const f = fixture(); const work = f.render().perform('test'); const result = f.result()
    result.availability = { state: 'available', checkedAt: '2026-09-13T20:00:00Z', detail: 'Observed success', retryAt: null }
    if (scenario === 'different revision') result.settings.revision = '10000000-0000-0000-0000-000000000002'
    if (scenario === 'configured only') result.availability.state = 'configured'
    if (scenario === 'failed status') result.availability.state = 'credentials_rejected'
    if (scenario === 'missing receipt time') result.availability.checkedAt = null
    f.calls[0]!.resolve(result); await work
    assert.equal(f.state.message, null)
    assert.match(f.state.error, /did not confirm success/)
    assert.equal(f.state.data.availability.state, 'test_unconfirmed')
    assert.equal(f.state.data.settings.revision, '10000000-0000-0000-0000-000000000001')
  })
}
test('a successful test receipt must belong to the exact saved revision but need not enable search', async () => {
  const f = fixture(); const work = f.render().perform('test'); const result = f.result()
  result.availability = { state: 'available', checkedAt: '2026-09-13T20:00:00Z', detail: 'Explicit success', retryAt: null }
  f.calls[0]!.resolve(result); await work
  assert.equal(f.state.error, null)
  assert.match(f.state.message, /successfully/)
  assert.equal(f.state.data.settings.enabled, false)
  assert.equal(f.state.data.availability.state, 'available')
})
test('a draft refused before sending reports only its own problem and keeps the typed key', async () => {
  const f = fixture(); f.state.apiKey = 'bad key'
  await f.render().perform('save')
  assert.equal(f.calls.length, 0)
  assert.equal(f.state.error, 'API keys must be printable ASCII without whitespace, up to 4,096 characters.')
  assert.equal(f.state.apiKey, 'bad key')
  assert.equal(f.state.busy, false)
  assert.equal(f.refs.synchronousBusy.current, false)
})
