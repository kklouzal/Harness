import { isRecord, isUuid } from './jsonValues.ts'

export type EbaySettingsData = {
  settings: {
    revision: string
    enabled: boolean
    clientId: string | null
    secretConfigured: boolean
    marketplace: string
    marketplaces: string[]
  }
  availability: { state: string; checkedAt: string | null; detail: string | null; retryAt: string | null }
}

export type EbayDraft = { enabled: boolean; marketplace: string; clientId: string; clientSecret: string }

const timestamp = (value: unknown) => value === null || typeof value === 'string' && Number.isFinite(Date.parse(value))
const marketplacePattern = /^EBAY_[A-Z]{2}$/
// eBay Client IDs and Client Secrets: printable ASCII without spaces (the server checks the same).
const credential = (value: string, maximum: number) => new RegExp(`^[\\x21-\\x7e]{1,${maximum}}$`).test(value)

/** The server's settings, checked: never a secret, and an enabled switch only with a saved keyset. */
export function readEbaySettings(value: unknown): EbaySettingsData {
  if (!isRecord(value) || !isRecord(value.settings) || !isRecord(value.availability)) throw new Error('Invalid eBay settings response.')
  const s = value.settings, a = value.availability
  if ('clientSecret' in s || 'secret' in s || !isUuid(s.revision) || typeof s.enabled !== 'boolean' || typeof s.secretConfigured !== 'boolean' ||
    s.enabled && !s.secretConfigured || (s.clientId !== null && (typeof s.clientId !== 'string' || !credential(s.clientId, 256))) ||
    (s.clientId !== null) !== s.secretConfigured ||
    !Array.isArray(s.marketplaces) || s.marketplaces.length === 0 || s.marketplaces.length > 50 ||
    !s.marketplaces.every(item => typeof item === 'string' && marketplacePattern.test(item)) || new Set(s.marketplaces).size !== s.marketplaces.length ||
    typeof s.marketplace !== 'string' || !s.marketplaces.includes(s.marketplace) ||
    typeof a.state !== 'string' || !/^[a-z_]{1,40}$/.test(a.state) || !timestamp(a.checkedAt) || !timestamp(a.retryAt) ||
    a.detail !== null && (typeof a.detail !== 'string' || a.detail.length > 1024)) throw new Error('Invalid eBay settings response.')
  return value as EbaySettingsData
}

/** The PUT body: a keyset is sent only when both parts were typed; removal ignores unsaved values and disables the tool. */
export function ebaySaveBody(data: EbaySettingsData, draft: EbayDraft, remove = false) {
  const saved = data.settings
  if (remove) return { expectedRevision: saved.revision, enabled: false, marketplace: saved.marketplace, credentialAction: 'remove' }
  const clientId = draft.clientId.trim(), clientSecret = draft.clientSecret
  if ((clientId || clientSecret) && !(clientId && clientSecret))
    throw new Error('Enter both the Client ID and the Client Secret to replace the keyset, or leave both blank to keep it.')
  if (clientId && !credential(clientId, 256)) throw new Error('The Client ID must be printable ASCII without spaces, up to 256 characters.')
  if (clientSecret && !credential(clientSecret, 1024)) throw new Error('The Client Secret must be printable ASCII without spaces, up to 1,024 characters.')
  if (draft.enabled && !saved.secretConfigured && !clientSecret) throw new Error('Enter and save a keyset before enabling ebay_search.')
  if (!saved.marketplaces.includes(draft.marketplace)) throw new Error('Choose a supported marketplace.')
  return { expectedRevision: saved.revision, enabled: draft.enabled, marketplace: draft.marketplace,
    credentialAction: clientSecret ? 'replace' : 'keep', ...(clientSecret ? { clientId, clientSecret } : {}) }
}

const marketplaceNames: Record<string, string> = {
  EBAY_US: 'United States (ebay.com)', EBAY_AT: 'Austria (ebay.at)', EBAY_AU: 'Australia (ebay.com.au)', EBAY_BE: 'Belgium (ebay.be)',
  EBAY_CA: 'Canada (ebay.ca)', EBAY_CH: 'Switzerland (ebay.ch)', EBAY_DE: 'Germany (ebay.de)', EBAY_ES: 'Spain (ebay.es)',
  EBAY_FR: 'France (ebay.fr)', EBAY_GB: 'United Kingdom (ebay.co.uk)', EBAY_HK: 'Hong Kong (ebay.com.hk)', EBAY_IE: 'Ireland (ebay.ie)',
  EBAY_IT: 'Italy (ebay.it)', EBAY_NL: 'Netherlands (ebay.nl)', EBAY_PL: 'Poland (ebay.pl)', EBAY_SG: 'Singapore (ebay.com.sg)',
}

/** "United States (ebay.com)"; an ID without a known name is shown as it is. */
export function ebayMarketplaceLabel(id: string): string {
  return marketplaceNames[id] ?? id
}
