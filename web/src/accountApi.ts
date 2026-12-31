import { isRecord } from './jsonValues.ts'

// Account routes (AccountEndpoints.cs). Everything here is metadata: no route exposes an account's private content.

/** `recoveryEmail` is the confirmed address, or null while none is confirmed.
 * `cloakUserId`: the account's own Cloak user id, as stored (32 lowercase hex digits), or null. */
export type OwnProfile = { id: string; username: string; displayName: string; role: string; recoveryEmailConfirmed: boolean; recoveryEmail: string | null; cloakUserId: string | null }
export type OwnSession = { id: string; createdAt: string; lastInteractiveAt: string; absoluteExpiresAt: string; clientLabel: string | null; current: boolean }
export type ManagedAccount = {
  id: string
  username: string
  displayName: string
  role: 'User' | 'Administrator'
  state: 'pending' | 'active' | 'disabled' | 'deleting'
  /** What a disablement or deletion still owes: a phase and a bounded code, never private detail. */
  settlement: { phase: string, blocker: string | null } | null
  createdAt: string
  activatedAt: string | null
  recoveryEmailConfirmed: boolean
  networkAllowlist: string[]
  /** The newest sign-in the audit recorded, or null when it holds none. */
  lastSignInAt: string | null
}
/** A deletion still finishing after its account row went (the purge removes it before the files): no name, only what it owes. */
export type RemovedAccount = { id: string; removed: true; settlement: { phase: string, blocker: string | null } }
export type AccountListEntry = ManagedAccount | RemovedAccount
export type IssuedInvitation = { accountId: string; activationUrl: string; expiresAt: string }
export type AuditEntry = { id: number; at: string; actorUserId: string | null; action: string; targetUserId: string | null; resourceClass: string | null; outcome: string }
export type MailSettings = { configured: boolean; host: string | null; port: number | null; username: string | null; hasPassword: boolean; fromAddress: string | null }

const text = (value: unknown): value is string => typeof value === 'string'
const nullableText = (value: unknown): value is string | null => value === null || text(value)
const date = (value: unknown): value is string => text(value) && Number.isFinite(Date.parse(value))
const nullableDate = (value: unknown): value is string | null => value === null || date(value)

function decodeRows<T>(value: unknown, decode: (row: unknown) => T, label: string): T[] {
  if (!Array.isArray(value)) throw new Error(`${label} returned an invalid response.`)
  return value.map(decode)
}

export function decodeOwnProfile(value: unknown): OwnProfile {
  if (!isRecord(value) || !text(value.id) || !text(value.username) || !text(value.displayName) || !text(value.role)
      || typeof value.recoveryEmailConfirmed !== 'boolean' || !nullableText(value.recoveryEmail ?? null)
      || !(value.cloakUserId === null || (typeof value.cloakUserId === 'string' && /^[0-9a-f]{32}$/.test(value.cloakUserId))))
    throw new Error('Your account returned an invalid response.')
  return { id: value.id, username: value.username, displayName: value.displayName, role: value.role, recoveryEmailConfirmed: value.recoveryEmailConfirmed,
    recoveryEmail: (value.recoveryEmail ?? null) as string | null, cloakUserId: value.cloakUserId }
}

/** The stored form of an entered Cloak user id (trimmed, hyphens removed, lowercase), '' to clear it, or null when it is not one. */
export function normalizeCloakUserId(value: string): string | null {
  const trimmed = value.trim()
  if (trimmed === '') return ''
  return /^(?:[0-9a-fA-F]{32}|[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})$/.test(trimmed)
    ? trimmed.replaceAll('-', '').toLowerCase() : null
}

export const decodeOwnSessions = (value: unknown): OwnSession[] => decodeRows(value, (row) => {
  if (!isRecord(row) || !text(row.id) || !date(row.createdAt) || !date(row.lastInteractiveAt) || !date(row.absoluteExpiresAt)
      || !nullableText(row.clientLabel) || typeof row.current !== 'boolean')
    throw new Error('Your sessions returned an invalid response.')
  return { id: row.id, createdAt: row.createdAt, lastInteractiveAt: row.lastInteractiveAt, absoluteExpiresAt: row.absoluteExpiresAt, clientLabel: row.clientLabel, current: row.current }
}, 'Your sessions')

const decodeSettlement = (value: unknown): ManagedAccount['settlement'] => isRecord(value) && text(value.phase)
  ? { phase: value.phase, blocker: text(value.blocker) ? value.blocker : null }
  : null

export const decodeManagedAccounts = (value: unknown): AccountListEntry[] => decodeRows(value, (row): AccountListEntry => {
  if (isRecord(row) && row.removed === true) {
    const settlement = decodeSettlement(row.settlement)
    if (!text(row.id) || row.state !== 'deleting' || settlement === null) throw new Error('The account list returned an invalid response.')
    return { id: row.id, removed: true, settlement }
  }
  if (!isRecord(row) || !text(row.id) || !text(row.username) || !text(row.displayName)
      || (row.role !== 'User' && row.role !== 'Administrator')
      || !['pending', 'active', 'disabled', 'deleting'].includes(row.state as string)
      || !date(row.createdAt) || !nullableDate(row.activatedAt) || typeof row.recoveryEmailConfirmed !== 'boolean'
      || !Array.isArray(row.networkAllowlist) || !row.networkAllowlist.every(text) || !nullableDate(row.lastSignInAt ?? null))
    throw new Error('The account list returned an invalid response.')
  return {
    id: row.id, username: row.username, displayName: row.displayName, role: row.role, state: row.state as ManagedAccount['state'],
    settlement: decodeSettlement(row.settlement),
    createdAt: row.createdAt, activatedAt: row.activatedAt, recoveryEmailConfirmed: row.recoveryEmailConfirmed, networkAllowlist: row.networkAllowlist as string[],
    lastSignInAt: (row.lastSignInAt ?? null) as string | null,
  }
}, 'The account list')

/** A link for one reader, shown once: it is a credential until redeemed, so it stays out of any storage. */
export function decodeIssuedInvitation(value: unknown): IssuedInvitation {
  if (!isRecord(value) || !text(value.accountId) || !text(value.activationUrl) || !date(value.expiresAt))
    throw new Error('The invitation returned an invalid response.')
  return { accountId: value.accountId, activationUrl: value.activationUrl, expiresAt: value.expiresAt }
}

export const decodeAuditEntries = (value: unknown): AuditEntry[] => decodeRows(value, (row) => {
  if (!isRecord(row) || !Number.isSafeInteger(row.id) || !date(row.at) || !nullableText(row.actorUserId) || !text(row.action)
      || !nullableText(row.targetUserId) || !nullableText(row.resourceClass) || !text(row.outcome))
    throw new Error('The audit list returned an invalid response.')
  return { id: row.id as number, at: row.at, actorUserId: row.actorUserId, action: row.action, targetUserId: row.targetUserId, resourceClass: row.resourceClass, outcome: row.outcome }
}, 'The audit list')

export function decodeMailSettings(value: unknown): MailSettings {
  if (!isRecord(value) || typeof value.configured !== 'boolean' || !nullableText(value.host)
      || !(value.port === null || Number.isSafeInteger(value.port)) || !nullableText(value.username)
      || typeof value.hasPassword !== 'boolean' || !nullableText(value.fromAddress))
    throw new Error('Mail settings returned an invalid response.')
  return { configured: value.configured, host: value.host, port: value.port as number | null, username: value.username, hasPassword: value.hasPassword, fromAddress: value.fromAddress }
}

export const accountProviderPaths = {
  list: '/api/account/providers',
  refresh: (kind: string) => `/api/account/providers/${encodeURIComponent(kind)}/refresh`,
  erase: (kind: string) => `/api/account/providers/${encodeURIComponent(kind)}/erase`,
  defaultChat: (providerId?: string) => providerId ? `/api/providers/default-chat/${encodeURIComponent(providerId)}` : '/api/providers/default-chat',
}

export const accountPaths = {
  accountRoot: (id: string) => `/api/admin/accounts/${encodeURIComponent(id)}`,
  account: (id: string, action: string) => `/api/admin/accounts/${encodeURIComponent(id)}/${action}`,
  session: (id: string) => `/api/account/sessions/${encodeURIComponent(id)}`,
}

/** One CIDR range a line; the server validates and canonicalizes each. */
export const allowlistRanges = (text: string): string[] => text.split(/\r?\n/).map((line) => line.trim()).filter((line) => line.length > 0)

// Account → Providers (AccountProviderEndpoints.cs): Codex and Claude Code only, from last-known metadata.
export type NativeProviderState = 'unknown' | 'signed_in' | 'sign_in_required'
export type NativeProviderModel = { id: string; displayName: string | null }
export type NativeProviderConfiguration = { id: string; name: string; model: string; requestTimeoutSeconds: number; enabled: boolean; displayOrder: number; isPersonalDefaultChat: boolean }
export type NativeProviderKind = {
  kind: 'codex' | 'claude-code'
  displayName: string
  status: { state: NativeProviderState; accountType: string | null; displayIdentifier: string | null; planType: string | null; refreshFailed: boolean; verifiedAt: string | null }
  models: NativeProviderModel[]
  configurations: NativeProviderConfiguration[]
}
export type ChatOption = { id: string; name: string; type: string; model: string; scope: 'instance' | 'personal' }
export type AccountProviders = {
  kinds: NativeProviderKind[]
  defaultChat: {
    personalProviderId: string | null
    instanceDefault: ChatOption | null
    options: ChatOption[]
    /** The saved preference when it can no longer be used (disabled, or no longer for conversations): new conversations fail until another is chosen. */
    personalUnavailable: ChatOption | null
  }
}

const invalidProviders = 'Your providers returned an invalid response.'

function decodeChatOption(value: unknown): ChatOption {
  if (!isRecord(value) || !text(value.id) || !text(value.name) || !text(value.type) || !text(value.model)
      || (value.scope !== 'instance' && value.scope !== 'personal')) throw new Error(invalidProviders)
  return { id: value.id, name: value.name, type: value.type, model: value.model, scope: value.scope }
}

export function decodeAccountProviders(value: unknown): AccountProviders {
  if (!isRecord(value) || !Array.isArray(value.kinds) || !isRecord(value.defaultChat) || !Array.isArray(value.defaultChat.options)
      || !nullableText(value.defaultChat.personalProviderId)) throw new Error(invalidProviders)
  const kinds = value.kinds.map((item): NativeProviderKind => {
    if (!isRecord(item) || (item.kind !== 'codex' && item.kind !== 'claude-code') || !text(item.displayName) || !isRecord(item.status)
        || !Array.isArray(item.models) || !Array.isArray(item.configurations)) throw new Error(invalidProviders)
    const status = item.status
    if ((status.state !== 'unknown' && status.state !== 'signed_in' && status.state !== 'sign_in_required') || !nullableText(status.accountType)
        || !nullableText(status.displayIdentifier) || !nullableText(status.planType) || typeof status.refreshFailed !== 'boolean'
        || !nullableDate(status.verifiedAt)) throw new Error(invalidProviders)
    return {
      kind: item.kind,
      displayName: item.displayName,
      status: { state: status.state, accountType: status.accountType, displayIdentifier: status.displayIdentifier, planType: status.planType, refreshFailed: status.refreshFailed, verifiedAt: status.verifiedAt },
      models: item.models.slice(0, 100).map((model): NativeProviderModel => {
        if (!isRecord(model) || !text(model.id)) throw new Error(invalidProviders)
        return { id: model.id, displayName: text(model.displayName) ? model.displayName : null }
      }),
      configurations: item.configurations.map((row): NativeProviderConfiguration => {
        if (!isRecord(row) || !text(row.id) || !text(row.name) || !text(row.model) || !Number.isInteger(row.requestTimeoutSeconds)
            || typeof row.enabled !== 'boolean' || !Number.isInteger(row.displayOrder) || typeof row.isPersonalDefaultChat !== 'boolean') throw new Error(invalidProviders)
        return { id: row.id, name: row.name, model: row.model, requestTimeoutSeconds: row.requestTimeoutSeconds as number, enabled: row.enabled, displayOrder: row.displayOrder as number, isPersonalDefaultChat: row.isPersonalDefaultChat }
      }),
    }
  })
  return {
    kinds,
    defaultChat: {
      personalProviderId: value.defaultChat.personalProviderId,
      instanceDefault: value.defaultChat.instanceDefault === null ? null : decodeChatOption(value.defaultChat.instanceDefault),
      options: value.defaultChat.options.map(decodeChatOption),
      personalUnavailable: value.defaultChat.personalUnavailable === null || value.defaultChat.personalUnavailable === undefined
        ? null : decodeChatOption(value.defaultChat.personalUnavailable),
    },
  }
}

/**
 * A session's browser and operating system, from the user agent the server recorded at sign-in ("Firefox on Windows").
 * Null when the text names neither: the caller then shows a generic label. Order matters: Harness Companion's window
 * also says which engine it uses, Edge and Opera also say Chrome, Chrome also says Safari, and Android also says Linux.
 */
export function sessionClientName(userAgent: string | null): string | null {
  if (!userAgent) return null
  const browser = /\bHarnessCompanion\//.test(userAgent) ? 'Harness Companion'
    : /\bEdg(?:e|A|iOS)?\//.test(userAgent) ? 'Edge'
    : /\bOPR\//.test(userAgent) ? 'Opera'
    : /\bFirefox\/|\bFxiOS\//.test(userAgent) ? 'Firefox'
    : /\bChrome\/|\bCriOS\//.test(userAgent) ? 'Chrome'
    : /\bSafari\//.test(userAgent) ? 'Safari'
    : null
  const system = /\bAndroid\b/.test(userAgent) ? 'Android'
    : /\b(?:iPhone|iPad|iPod)\b/.test(userAgent) ? 'iOS'
    : /\bWindows\b/.test(userAgent) ? 'Windows'
    : /\bCrOS\b/.test(userAgent) ? 'ChromeOS'
    : /\bMac OS X\b|\bMacintosh\b/.test(userAgent) ? 'macOS'
    : /\bLinux\b|\bX11\b/.test(userAgent) ? 'Linux'
    : null
  if (browser && system) return `${browser} on ${system}`
  return browser ?? system
}

/**
 * What an account's unfinished disablement or deletion waits for, in words (docs/accounts.md "Settlement" has the full table and
 * what to do). An unknown code is shown as it is, so a newer server's blocker still reads as something.
 */
const settlementBlockers: Record<string, string> = {
  runtime_quarantined: 'its execution Pod has not been proved stopped',
  runtime_unavailable: 'its execution Pod has not been proved stopped',
  runtime_draining: 'its execution Pod is stopping',
  runs_active: 'its runs are ending',
  jobs_active: 'its background jobs are ending',
  job_process_unsettled: 'a background job\u2019s process has not ended',
  subagents_unsettled: 'its subagents are ending',
  device_calls_active: 'a call on one of its devices is still open',
  background_work_live: 'background model work has not ended',
  terminals_unsettled: 'a project terminal is closing',
  mcp_closing: 'an MCP session is closing',
  channel_sending: 'a channel message is being sent',
  voice_playing: 'voice audio is playing',
  run_still_finishing: 'a run is finishing',
  browser_cleanup_unconfirmed: 'a browser is closing',
  project_share_unavailable: 'a project share cannot be unmounted',
  share_still_mounted: 'a project share is still mounted',
  storage_unavailable: 'storage is unavailable',
  database_unavailable: 'the database was unavailable; retrying',
  kubernetes_unavailable: 'Kubernetes was unavailable; retrying',
  settlement_timed_out: 'the last attempt timed out; retrying',
  settlement_failed: 'the last attempt failed; retrying (see the server log)',
}

export const settlementBlockerText = (blocker: string): string => settlementBlockers[blocker] ?? blocker

/** The audit's areas: the first part of an action (`account.disable` is in `account`), as `GET /api/admin/audit?area=` takes it. */
export const auditAreas = [
  { value: 'account', label: 'Accounts' },
  { value: 'session', label: 'Sign-ins' },
  { value: 'mail', label: 'Mail settings' },
  { value: 'feedback', label: 'Feedback' },
  { value: 'ssh', label: 'SSH hosts and keys' },
  { value: 'mcp', label: 'MCP servers' },
  { value: 'ebay', label: 'eBay settings' },
  { value: 'voice_device', label: 'Voice devices' },
] as const

/** The audit list's query: a page of `limit` before an event ID, optionally one area and one account (as actor or target). */
export function auditQuery(limit: number, before: number | null, area: string, account: string): string {
  const query = new URLSearchParams({ limit: String(limit) })
  if (before !== null) query.set('before', String(before))
  if (area) query.set('area', area)
  if (account) query.set('account', account)
  return `/api/admin/audit?${query}`
}
