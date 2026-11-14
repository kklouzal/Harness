import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { stripTypeScriptTypes } from 'node:module'
import test from 'node:test'
import { jsonRequest } from './appApi.ts'
import { ebaySaveBody, readEbaySettings } from './ebaySettings.ts'

// Runs the component's own request and adoption code (as webSearchSettingsRequests.test.ts does), not rendered React.
const source = readFileSync(new URL('./EbaySettings.tsx', import.meta.url), 'utf8')
const begin = source.indexOf('  function adopt('), end = source.indexOf('  useEffect(', begin)
assert.ok(begin > 0 && end > begin)
const methods = source.slice(begin, end)
const keys = ['data', 'enabled', 'marketplace', 'clientId', 'clientSecret', 'active', 'synchronousBusy',
  'setData', 'setEnabled', 'setMarketplace', 'setClientId', 'setClientSecret', 'setBusy', 'setMessage', 'setError',
  'request', 'readEbaySettings', 'ebaySaveBody', 'jsonRequest']
const create = new Function(stripTypeScriptTypes(`function create({${keys.join(',')}}) { ${methods}\nreturn { perform }; }`, { mode: 'strip' }) + '\nreturn create;')() as
  (env: Record<string, any>) => { perform(action: string): Promise<void> }
function fixture() {
  const data = { settings: { revision: '10000000-0000-0000-0000-000000000001', enabled: false, clientId: 'Harness-PRD-1', secretConfigured: true,
    marketplace: 'EBAY_US', marketplaces: ['EBAY_US', 'EBAY_GB'] }, availability: { state: 'configured', checkedAt: null, detail: null, retryAt: null } }
  const state: Record<string, any> = { data, enabled: false, marketplace: 'EBAY_US', clientId: '', clientSecret: '', busy: false, message: null, error: null }
  const refs = { active: { current: null as AbortController | null }, synchronousBusy: { current: false } }
  const calls: Array<{ path: string; init: RequestInit; resolve(value: unknown): void; reject(error: Error): void }> = []
  const shared: Record<string, any> = { ...refs, readEbaySettings, ebaySaveBody, jsonRequest,
    request: (path: string, init: RequestInit) => new Promise((resolve, reject) => calls.push({ path, init, resolve, reject })) }
  for (const key of Object.keys(state)) shared['set' + key[0]!.toUpperCase() + key.slice(1)] = (value: unknown) => { state[key] = value }
  return { state, refs, calls, render: () => create({ ...state, ...shared }), result: () => structuredClone(data) }
}

test('the submitted secret is cleared at once and never restored, even when the answer is lost', async () => {
  const f = fixture(); f.state.clientId = 'New-PRD'; f.state.clientSecret = 'NEW_PRIVATE_SECRET'
  const work = f.render().perform('save')
  assert.equal(f.state.clientSecret, ''); assert.equal(f.state.clientId, '')
  assert.equal(f.calls[0]!.path, '/api/ebay/settings'); assert.equal(f.calls[0]!.init.method, 'PUT')
  assert.equal(JSON.parse(f.calls[0]!.init.body as string).clientSecret, 'NEW_PRIVATE_SECRET')
  f.calls[0]!.reject(new Error('Connection lost')); await work
  assert.equal(f.state.clientSecret, ''); assert.match(f.state.error, /Reload settings/); assert.equal(f.state.message, null)
})
test('same-tick actions cannot overlap', async () => {
  const f = fixture(); const first = f.render().perform('save'); const second = f.render().perform('test')
  assert.equal(f.calls.length, 1); f.calls[0]!.resolve(f.result()); await Promise.all([first, second])
  assert.equal(f.refs.synchronousBusy.current, false)
})
test('the test posts only the saved revision and confirms success only for it', async () => {
  const f = fixture(); f.state.clientSecret = 'UNSAVED'; const work = f.render().perform('test')
  assert.equal(f.calls[0]!.path, '/api/ebay/test'); assert.equal(f.calls[0]!.init.method, 'POST')
  assert.deepEqual(JSON.parse(f.calls[0]!.init.body as string), { expectedRevision: f.state.data.settings.revision })
  const result = f.result(); result.availability = { state: 'available', checkedAt: '2026-11-14T12:00:00Z', detail: 'ok', retryAt: null }
  f.calls[0]!.resolve(result); await work
  assert.equal(f.state.clientSecret, 'UNSAVED'); assert.equal(f.state.error, null); assert.match(f.state.message, /token/)
})
for (const scenario of ['different revision', 'failed status', 'missing time']) {
  test(`a test reply without confirmed matching success is not shown as success: ${scenario}`, async () => {
    const f = fixture(); const work = f.render().perform('test'); const result = f.result()
    result.availability = { state: 'available', checkedAt: '2026-11-14T12:00:00Z', detail: null, retryAt: null }
    if (scenario === 'different revision') result.settings.revision = '10000000-0000-0000-0000-000000000002'
    if (scenario === 'failed status') result.availability.state = 'credentials_rejected'
    if (scenario === 'missing time') result.availability.checkedAt = null
    f.calls[0]!.resolve(result); await work
    assert.equal(f.state.message, null); assert.match(f.state.error, /did not confirm success/)
    assert.equal(f.state.data.availability.state, 'test_unconfirmed')
  })
}
test('a draft refused before sending keeps the typed fields and sends nothing', async () => {
  const f = fixture(); f.state.clientId = 'only-id'
  await f.render().perform('save')
  assert.equal(f.calls.length, 0); assert.match(f.state.error, /both/); assert.equal(f.state.clientId, 'only-id')
  assert.equal(f.refs.synchronousBusy.current, false)
})
