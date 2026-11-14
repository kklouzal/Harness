import assert from 'node:assert/strict'
import test from 'node:test'
import { ebayMarketplaceLabel, ebaySaveBody, readEbaySettings, type EbaySettingsData } from './ebaySettings.ts'

export const sample: EbaySettingsData = {
  settings: { revision: '10000000-0000-0000-0000-000000000001', enabled: false, clientId: 'Harness-PRD-0123', secretConfigured: true,
    marketplace: 'EBAY_US', marketplaces: ['EBAY_US', 'EBAY_GB', 'EBAY_DE'] },
  availability: { state: 'configured', checkedAt: null, detail: null, retryAt: null },
}
const copy = () => structuredClone(sample)
const draft = { enabled: false, marketplace: 'EBAY_US', clientId: '', clientSecret: '' }

test('a valid response carries the Client ID but never a secret, and status apart from the switch', () => {
  const data = copy(); data.availability.state = 'available'; data.availability.checkedAt = '2026-11-14T12:00:00Z'
  assert.equal(readEbaySettings(data), data)
  const empty = copy(); empty.settings.clientId = null; empty.settings.secretConfigured = false
  assert.equal(readEbaySettings(empty), empty)
})
for (const change of [
  { clientSecret: 'MUST_NOT_RETURN' }, { secret: 'MUST_NOT_RETURN' }, { revision: 'x' }, { enabled: 'true' },
  { enabled: true, secretConfigured: false, clientId: null }, { clientId: null }, { clientId: 'has space' },
  { marketplace: 'EBAY_XX' }, { marketplaces: ['EBAY_US', 'EBAY_US'] }, { marketplaces: ['US'], marketplace: 'US' },
]) {
  test(`reject malformed or secret-bearing settings ${Object.keys(change).join(',')}`, () =>
    assert.throws(() => readEbaySettings({ ...copy(), settings: { ...copy().settings, ...change } })))
}
test('invalid status is not presented as a successful connection', () => {
  for (const change of [{ checkedAt: 'bad' }, { state: '' }, { detail: 3 }, { retryAt: 'never' }])
    assert.throws(() => readEbaySettings({ ...copy(), availability: { ...copy().availability, ...change } }))
  for (const bad of [null, [], {}, { settings: {}, availability: {} }]) assert.throws(() => readEbaySettings(bad))
})
test('blank fields keep the saved keyset; the save is revision guarded', () => {
  assert.deepEqual(ebaySaveBody(copy(), { ...draft, enabled: true, marketplace: 'EBAY_GB' }), {
    expectedRevision: sample.settings.revision, enabled: true, marketplace: 'EBAY_GB', credentialAction: 'keep' })
})
test('a replacement sends both parts, trimmed Client ID', () => {
  assert.deepEqual(ebaySaveBody(copy(), { ...draft, clientId: ' New-PRD-1 ', clientSecret: 'PRD-NEW-SECRET' }), {
    expectedRevision: sample.settings.revision, enabled: false, marketplace: 'EBAY_US', credentialAction: 'replace',
    clientId: 'New-PRD-1', clientSecret: 'PRD-NEW-SECRET' })
})
test('half a keyset or an invalid one never becomes a request', () => {
  assert.throws(() => ebaySaveBody(copy(), { ...draft, clientId: 'only-id' }), /both/)
  assert.throws(() => ebaySaveBody(copy(), { ...draft, clientSecret: 'only-secret' }), /both/)
  for (const clientSecret of ['with space', 'unicode-😀', 'x'.repeat(1025)])
    assert.throws(() => ebaySaveBody(copy(), { ...draft, clientId: 'id', clientSecret }))
  assert.throws(() => ebaySaveBody(copy(), { ...draft, marketplace: 'EBAY_XX' }), /marketplace/)
})
test('enabling needs a saved or entered keyset', () => {
  const data = copy(); data.settings.clientId = null; data.settings.secretConfigured = false
  assert.throws(() => ebaySaveBody(data, { ...draft, enabled: true }), /keyset/)
  assert.equal(ebaySaveBody(data, { ...draft, enabled: true, clientId: 'id', clientSecret: 'secret' }).credentialAction, 'replace')
})
test('removal ignores unsaved values and disables the tool', () => {
  assert.deepEqual(ebaySaveBody(copy(), { enabled: true, marketplace: 'EBAY_DE', clientId: 'UNSAVED', clientSecret: 'UNSAVED' }, true), {
    expectedRevision: sample.settings.revision, enabled: false, marketplace: 'EBAY_US', credentialAction: 'remove' })
})
test('marketplaces are named with their site', () => {
  assert.equal(ebayMarketplaceLabel('EBAY_GB'), 'United Kingdom (ebay.co.uk)')
  assert.equal(ebayMarketplaceLabel('EBAY_ZZ'), 'EBAY_ZZ')
})
