import { isRecord } from './jsonValues.ts'

// Account routes (AccountEndpoints.cs). Everything here is metadata: no route exposes an account's private content.

export type OwnProfile = { id: string; username: string; displayName: string; role: string; recoveryEmailConfirmed: boolean }
export type OwnSession = { id: string; createdAt: string; lastInteractiveAt: string; absoluteExpiresAt: string; clientLabel: string | null; current: boolean }
export type ManagedAccount = {
  id: string
  username: string
  displayName: string
  role: 'User' | 'Administrator'
  state: 'pending' | 'active' | 'disabled' | 'deleting'
  createdAt: string
  activatedAt: string | null
  recoveryEmailConfirmed: boolean
  networkAllowlist: string[]
}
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
      || typeof value.recoveryEmailConfirmed !== 'boolean')
    throw new Error('Your account returned an invalid response.')
  return { id: value.id, username: value.username, displayName: value.displayName, role: value.role, recoveryEmailConfirmed: value.recoveryEmailConfirmed }
}

export const decodeOwnSessions = (value: unknown): OwnSession[] => decodeRows(value, (row) => {
  if (!isRecord(row) || !text(row.id) || !date(row.createdAt) || !date(row.lastInteractiveAt) || !date(row.absoluteExpiresAt)
      || !nullableText(row.clientLabel) || typeof row.current !== 'boolean')
    throw new Error('Your sessions returned an invalid response.')
  return { id: row.id, createdAt: row.createdAt, lastInteractiveAt: row.lastInteractiveAt, absoluteExpiresAt: row.absoluteExpiresAt, clientLabel: row.clientLabel, current: row.current }
}, 'Your sessions')

export const decodeManagedAccounts = (value: unknown): ManagedAccount[] => decodeRows(value, (row) => {
  if (!isRecord(row) || !text(row.id) || !text(row.username) || !text(row.displayName)
      || (row.role !== 'User' && row.role !== 'Administrator')
      || !['pending', 'active', 'disabled', 'deleting'].includes(row.state as string)
      || !date(row.createdAt) || !nullableDate(row.activatedAt) || typeof row.recoveryEmailConfirmed !== 'boolean'
      || !Array.isArray(row.networkAllowlist) || !row.networkAllowlist.every(text))
    throw new Error('The account list returned an invalid response.')
  return {
    id: row.id, username: row.username, displayName: row.displayName, role: row.role, state: row.state as ManagedAccount['state'],
    createdAt: row.createdAt, activatedAt: row.activatedAt, recoveryEmailConfirmed: row.recoveryEmailConfirmed, networkAllowlist: row.networkAllowlist as string[],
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

export const accountPaths = {
  account: (id: string, action: string) => `/api/admin/accounts/${encodeURIComponent(id)}/${action}`,
  session: (id: string) => `/api/account/sessions/${encodeURIComponent(id)}`,
}

/** One CIDR range a line; the server validates and canonicalizes each. */
export const allowlistRanges = (text: string): string[] => text.split(/\r?\n/).map((line) => line.trim()).filter((line) => line.length > 0)
