import { isRecord, isUuid } from './jsonValues.ts'

export type WebSearchSettingsData = {
  settings: {
    revision: string
    enabled: boolean
    keyConfigured: boolean
    safeSearch: 'off' | 'moderate' | 'strict'
    country: string
    language: string
    countries: string[]
    languages: string[]
  }
  availability: { state: string; checkedAt: string | null; detail: string | null; retryAt: string | null }
}
const timestamp = (value: unknown) => value === null || typeof value === 'string' && Number.isFinite(Date.parse(value))
const codes = (value: unknown, pattern: RegExp): value is string[] => Array.isArray(value) && value.length > 0 && value.length <= 100 &&
  value.every(item => typeof item === 'string' && pattern.test(item)) && new Set(value).size === value.length

export function readWebSearchSettings(value: unknown): WebSearchSettingsData {
  if (!isRecord(value) || !isRecord(value.settings) || !isRecord(value.availability)) throw new Error('Invalid Web Search settings response.')
  const s = value.settings, a = value.availability
  if ('apiKey' in s || 'key' in s || !isUuid(s.revision) ||
    typeof s.enabled !== 'boolean' || typeof s.keyConfigured !== 'boolean' || s.enabled && !s.keyConfigured ||
    s.safeSearch !== 'off' && s.safeSearch !== 'moderate' && s.safeSearch !== 'strict' ||
    !codes(s.countries, /^(?:[A-Z]{2}|ALL)$/) || !codes(s.languages, /^[a-z]{2}(?:-[a-z]{2,4})?$/) ||
    typeof s.country !== 'string' || !s.countries.includes(s.country) || typeof s.language !== 'string' || !s.languages.includes(s.language) ||
    typeof a.state !== 'string' || !/^[a-z_]{1,40}$/.test(a.state) || !timestamp(a.checkedAt) || !timestamp(a.retryAt) ||
    a.detail !== null && (typeof a.detail !== 'string' || a.detail.length > 1024)) throw new Error('Invalid Web Search settings response.')
  return value as WebSearchSettingsData
}

export function webSearchSaveBody(data: WebSearchSettingsData, draft: {
  enabled: boolean; safeSearch: string; country: string; language: string; apiKey: string
}, remove = false) {
  const saved = data.settings
  if (remove) return { expectedRevision: saved.revision, enabled: false, safeSearch: saved.safeSearch,
    country: saved.country, language: saved.language, keyAction: 'remove' }
  if (draft.apiKey && !/^[\x21-\x7e]{1,4096}$/.test(draft.apiKey))
    throw new Error('API keys must be printable ASCII without whitespace, up to 4,096 characters.')
  if (draft.enabled && !saved.keyConfigured && !draft.apiKey) throw new Error('Enter and save a Brave key before enabling search.')
  if (!['off', 'moderate', 'strict'].includes(draft.safeSearch) || !saved.countries.includes(draft.country) || !saved.languages.includes(draft.language))
    throw new Error('Choose supported search defaults.')
  return { expectedRevision: saved.revision, enabled: draft.enabled, safeSearch: draft.safeSearch,
    country: draft.country, language: draft.language, keyAction: draft.apiKey ? 'replace' : 'keep',
    ...(draft.apiKey ? { apiKey: draft.apiKey } : {}) }
}

/**
 * A country or language code with its English name, for the defaults' pickers: "United States (US)", "German (de)".
 * `ALL` is Brave's worldwide results; a code the browser cannot name stays as it is.
 */
export function webSearchCodeLabel(code: string, kind: 'region' | 'language'): string {
  if (kind === 'region' && code === 'ALL') return 'All countries (ALL)'
  try {
    const name = new Intl.DisplayNames(['en'], { type: kind }).of(code)
    return name && name.toLowerCase() !== code.toLowerCase() ? `${name} (${code})` : code
  } catch {
    return code
  }
}
