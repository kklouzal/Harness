import assert from 'node:assert/strict'
import test from 'node:test'
import { readWebSearchSettings, webSearchCodeLabel, webSearchSaveBody, type WebSearchSettingsData } from './webSearchSettings.ts'

export const sample: WebSearchSettingsData = {
  settings: { revision: '10000000-0000-0000-0000-000000000001', enabled: false, keyConfigured: true,
    safeSearch: 'moderate', country: 'US', language: 'en', countries: ['US', 'GB', 'ALL'], languages: ['en', 'de', 'zh-hans'] },
  availability: { state: 'configured', checkedAt: null, detail: null, retryAt: null },
}
const copy = () => structuredClone(sample)

test('valid configuration remains credential-free and reports availability separately from enabled', () => {
  const data = copy(); data.availability.state = 'available'; data.availability.checkedAt = '2026-09-13T12:00:00Z'
  assert.equal(readWebSearchSettings(data), data)
  assert.equal(data.settings.enabled, false)
  assert.ok(!('apiKey' in data.settings))
})
for (const bad of [null, [], {}, { settings: {}, availability: {} }]) {
  test(`reject incomplete search settings ${JSON.stringify(bad)}`, () => assert.throws(() => readWebSearchSettings(bad)))
}
for (const change of [
  { enabled: 'true' }, { revision: 'not-a-uuid' }, { safeSearch: 'loose' }, { country: 'ZZ' },
  { countries: ['US', 'US'] }, { languages: [] }, { language: 'unknown' },
  { apiKey: 'MUST_NOT_RETURN' }, { key: 'MUST_NOT_RETURN' }, { enabled: true, keyConfigured: false },
]) {
  test(`reject malformed or secret-bearing settings fields ${Object.keys(change).join(',')}`, () => {
    const data = { ...copy(), settings: { ...copy().settings, ...change } }
    assert.throws(() => readWebSearchSettings(data))
  })
}
test('invalid availability is not presented as a successful connection', () => {
  for (const change of [{ checkedAt: 'not-a-date' }, { state: '' }, { detail: 12 }, { retryAt: 'bad' }])
    assert.throws(() => readWebSearchSettings({ ...copy(), availability: { ...copy().availability, ...change } }))
})
test('blank credential preserves the existing key while full settings are revision guarded', () => {
  const data = copy()
  assert.deepEqual(webSearchSaveBody(data, { enabled: true, safeSearch: 'strict', country: 'GB', language: 'en', apiKey: '' }), {
    expectedRevision: data.settings.revision, enabled: true, safeSearch: 'strict', country: 'GB', language: 'en', keyAction: 'keep',
  })
})
test('replacement includes only the deliberately entered key', () => {
  const body = webSearchSaveBody(copy(), { enabled: false, safeSearch: 'moderate', country: 'US', language: 'en', apiKey: 'NEW_KEY' })
  assert.equal(body.keyAction, 'replace'); assert.equal('apiKey' in body && body.apiKey, 'NEW_KEY')
})
test('remove uses the last acknowledged defaults, disables search, and cannot apply unsaved form values', () => {
  assert.deepEqual(webSearchSaveBody(copy(), { enabled: true, safeSearch: 'off', country: 'GB', language: 'de', apiKey: 'UNSAVED' }, true), {
    expectedRevision: sample.settings.revision, enabled: false, safeSearch: 'moderate', country: 'US', language: 'en', keyAction: 'remove',
  })
})
test('invalid credentials never create a request payload', () => {
  for (const apiKey of [' space ', 'unicode-😀', 'line\nfeed', 'x'.repeat(4097)])
    assert.throws(() => webSearchSaveBody(copy(), { enabled: true, safeSearch: 'moderate', country: 'US', language: 'en', apiKey }))
})
test('a missing key cannot be enabled by a form toggle alone', () => {
  const data = copy(); data.settings.keyConfigured = false
  assert.throws(() => webSearchSaveBody(data, { enabled: true, safeSearch: 'moderate', country: 'US', language: 'en', apiKey: '' }))
})

test('country and language codes are shown with their names', () => {
  assert.equal(webSearchCodeLabel('US', 'region'), 'United States (US)')
  assert.equal(webSearchCodeLabel('ALL', 'region'), 'All countries (ALL)')
  assert.equal(webSearchCodeLabel('de', 'language'), 'German (de)')
  assert.match(webSearchCodeLabel('zh-hans', 'language'), /Chinese.*\(zh-hans\)/)
  // A code without a known name is shown as it is, never as an error.
  assert.equal(webSearchCodeLabel('zz', 'language'), 'zz')
})
