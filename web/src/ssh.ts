// Devices → SSH: keys Harness holds and the hosts agents may reach (docs/design/ssh-implementation.md sections 3, 4 and 6).
import { ApiError } from './appApi.ts'
import { isOneOf, isRecord, isUuid } from './jsonValues.ts'


const sshKeyAlgorithms = ['ssh-ed25519', 'ssh-rsa', 'ecdsa-sha2-nistp256', 'ecdsa-sha2-nistp384', 'ecdsa-sha2-nistp521'] as const
export const sshPlatforms = ['linux', 'routeros', 'windows', 'other'] as const
const hostStates = ['ready', 'not_pinned', 'disabled'] as const

export type SshKeyAlgorithm = typeof sshKeyAlgorithms[number]
export type SshPlatform = typeof sshPlatforms[number]

export type SshKey = {
  id: string
  name: string
  algorithm: SshKeyAlgorithm
  /** "<type> <base64>", without a comment. */
  publicKey: string
  fingerprint: string
  origin: 'generated' | 'imported'
  createdAt: string
  /** Names of the hosts that use this key. */
  hosts: string[]
}

export type SshHost = {
  id: string
  name: string
  address: string
  port: number
  username: string
  keyId: string
  keyName: string
  platform: SshPlatform
  tags: string[]
  notes: string
  enabled: boolean
  state: typeof hostStates[number]
  hostKey: { algorithm: string; fingerprint: string; pinnedAt: string } | null
  /** The last different host key a call saw; the pin is never replaced automatically. */
  mismatch: { fingerprint: string; at: string | null } | null
  lastStatus: string | null
  lastCheckedAt: string | null
  revision: number
  createdAt: string
  updatedAt: string
}

export type SshInventory = { available: boolean; unavailableReason: string | null; keys: SshKey[]; hosts: SshHost[] }

export type SshTestResult = {
  status: string
  hostKey: { algorithm: string; fingerprint: string } | null
  pinned: boolean
  matches: boolean
  auth: 'ok' | 'refused' | null
  error: string | null
  host: SshHost | null
}

const text = (value: unknown): value is string => typeof value === 'string'
const filled = (value: unknown): value is string => text(value) && value.length > 0
const nullableText = (value: unknown): value is string | null => value === null || text(value)
const date = (value: unknown): value is string => text(value) && Number.isFinite(Date.parse(value))
const nullableDate = (value: unknown): value is string | null => value === null || date(value)
const stringArray = (value: unknown): value is string[] => Array.isArray(value) && value.every(text)

export function decodeSshKey(value: unknown): SshKey {
  if (!isRecord(value) || !isUuid(value.id) || !filled(value.name) || !isOneOf(sshKeyAlgorithms, value.algorithm)
      || !filled(value.publicKey) || !filled(value.fingerprint) || value.origin !== 'generated' && value.origin !== 'imported'
      || !date(value.createdAt) || !stringArray(value.hosts))
    throw new Error('SSH key data is invalid.')
  return { id: value.id, name: value.name, algorithm: value.algorithm, publicKey: value.publicKey, fingerprint: value.fingerprint,
    origin: value.origin, createdAt: value.createdAt, hosts: value.hosts }
}

export function decodeSshHost(value: unknown): SshHost {
  if (!isRecord(value) || !isUuid(value.id) || !filled(value.name) || !filled(value.address)
      || !Number.isSafeInteger(value.port) || (value.port as number) < 1 || (value.port as number) > 65_535
      || !filled(value.username) || !isUuid(value.keyId) || !text(value.keyName) || !isOneOf(sshPlatforms, value.platform)
      || !stringArray(value.tags) || !text(value.notes) || typeof value.enabled !== 'boolean' || !isOneOf(hostStates, value.state)
      || !nullableText(value.lastStatus) || !nullableDate(value.lastCheckedAt)
      || !Number.isSafeInteger(value.revision) || !date(value.createdAt) || !date(value.updatedAt))
    throw new Error('SSH host data is invalid.')
  let hostKey: SshHost['hostKey'] = null
  if (value.hostKey !== null) {
    const pin = value.hostKey
    if (!isRecord(pin) || !filled(pin.algorithm) || !filled(pin.fingerprint) || !date(pin.pinnedAt)) throw new Error('SSH host data is invalid.')
    hostKey = { algorithm: pin.algorithm, fingerprint: pin.fingerprint, pinnedAt: pin.pinnedAt }
  }
  let mismatch: SshHost['mismatch'] = null
  if (value.mismatch !== null) {
    const seen = value.mismatch
    if (!isRecord(seen) || !filled(seen.fingerprint) || !nullableDate(seen.at)) throw new Error('SSH host data is invalid.')
    mismatch = { fingerprint: seen.fingerprint, at: seen.at }
  }
  // The server derives the state from these; a contradiction means the row is not what it claims.
  const expectedState = !value.enabled ? 'disabled' : hostKey === null ? 'not_pinned' : 'ready'
  if (value.state !== expectedState) throw new Error('SSH host data is invalid.')
  return { id: value.id, name: value.name, address: value.address, port: value.port as number, username: value.username,
    keyId: value.keyId, keyName: value.keyName, platform: value.platform, tags: value.tags, notes: value.notes, enabled: value.enabled,
    state: value.state, hostKey, mismatch, lastStatus: value.lastStatus, lastCheckedAt: value.lastCheckedAt,
    revision: value.revision as number, createdAt: value.createdAt, updatedAt: value.updatedAt }
}

export function decodeSshInventory(value: unknown): SshInventory {
  if (!isRecord(value) || typeof value.available !== 'boolean' || !nullableText(value.unavailableReason)
      || !Array.isArray(value.keys) || !Array.isArray(value.hosts))
    throw new Error('The SSH inventory is invalid.')
  return { available: value.available, unavailableReason: value.unavailableReason, keys: value.keys.map(decodeSshKey), hosts: value.hosts.map(decodeSshHost) }
}

export function decodeSshTestResult(value: unknown): SshTestResult {
  if (!isRecord(value) || !filled(value.status) || typeof value.pinned !== 'boolean' || typeof value.matches !== 'boolean'
      || !(value.auth === null || value.auth === 'ok' || value.auth === 'refused') || !nullableText(value.error))
    throw new Error('The SSH test result is invalid.')
  let hostKey: SshTestResult['hostKey'] = null
  if (value.hostKey !== null) {
    const seen = value.hostKey
    if (!isRecord(seen) || !filled(seen.algorithm) || !filled(seen.fingerprint)) throw new Error('The SSH test result is invalid.')
    hostKey = { algorithm: seen.algorithm, fingerprint: seen.fingerprint }
  }
  // Confirming a key needs the key the host presented.
  if (value.status === 'host_key_unconfirmed' && hostKey === null) throw new Error('The SSH test result is invalid.')
  return { status: value.status, hostKey, pinned: value.pinned, matches: value.matches, auth: value.auth, error: value.error,
    host: value.host === null ? null : decodeSshHost(value.host) }
}

/** A server refusal ({error, code, field, detail}) reduced to what the forms show. */
export type SshRefusal = { message: string; code: string | null; field: string | null; hosts: string[] }

export function sshRefusal(failure: unknown, fallback: string): SshRefusal {
  if (!(failure instanceof ApiError)) return { message: failure instanceof Error ? failure.message : fallback, code: null, field: null, hosts: [] }
  const body = isRecord(failure.details) ? failure.details : {}
  const field = text(body.field) ? body.field : null
  const detail = isRecord(body.detail) ? body.detail : {}
  return { message: failure.message, code: failure.code, field, hosts: stringArray(detail.hosts) ? detail.hosts : [] }
}

// Host form ------------------------------------------------------------------------------------------------------------

const SSH_HOST_NAME = /^[a-z0-9][a-z0-9._-]{0,62}$/
const SSH_TAG = /^[a-z0-9][a-z0-9._-]{0,31}$/
const SSH_USERNAME = /^[\x21-\x7e]{1,64}$/
export const SSH_NOTES_MAXIMUM = 2000
const SSH_TAGS_MAXIMUM = 16

export type SshHostDraft = {
  name: string
  address: string
  port: string
  username: string
  keyId: string
  platform: SshPlatform
  tags: string
  notes: string
  enabled: boolean
}

export type SshHostField = 'name' | 'address' | 'port' | 'username' | 'keyId' | 'platform' | 'tags' | 'notes'

export function sshHostDraft(host: SshHost | null, keys: SshKey[]): SshHostDraft {
  if (host) return { name: host.name, address: host.address, port: String(host.port), username: host.username, keyId: host.keyId,
    platform: host.platform, tags: host.tags.join(' '), notes: host.notes, enabled: host.enabled }
  return { name: '', address: '', port: '22', username: '', keyId: keys[0]?.id ?? '', platform: 'linux', tags: '', notes: '', enabled: true }
}

/** Comma- or space-separated tags, lowercased and de-duplicated, in the order typed. */
export const parseSshTags = (value: string): string[] =>
  [...new Set(value.split(/[\s,]+/).map((tag) => tag.toLowerCase()).filter((tag) => tag.length > 0))]

/** The first problem with each field, for feedback before the server's own validation. */
export function sshHostDraftErrors(draft: SshHostDraft): Partial<Record<SshHostField, string>> {
  const errors: Partial<Record<SshHostField, string>> = {}
  if (!SSH_HOST_NAME.test(draft.name.trim().toLowerCase()))
    errors.name = 'Use lowercase letters, digits, “.”, “_” and “-”, starting with a letter or digit, at most 63 characters.'
  if (draft.address.trim().length === 0) errors.address = 'Enter a hostname or an IP address.'
  const port = Number(draft.port)
  if (!/^\d+$/.test(draft.port.trim()) || port < 1 || port > 65_535) errors.port = 'The port is a number from 1 to 65535.'
  if (!SSH_USERNAME.test(draft.username.trim())) errors.username = 'The user name is 1–64 printable characters without spaces.'
  if (!draft.keyId) errors.keyId = 'Choose a key.'
  const tags = parseSshTags(draft.tags)
  if (tags.length > SSH_TAGS_MAXIMUM) errors.tags = `At most ${SSH_TAGS_MAXIMUM} tags.`
  else if (tags.some((tag) => !SSH_TAG.test(tag))) errors.tags = 'Each tag uses letters, digits, “.”, “_” and “-”, starting with a letter or digit, at most 32 characters.'
  if (draft.notes.length > SSH_NOTES_MAXIMUM) errors.notes = `Notes are at most ${SSH_NOTES_MAXIMUM} characters.`
  return errors
}

/** The POST/PUT body; an update adds `expectedRevision`. */
export function sshHostBody(draft: SshHostDraft, expectedRevision?: number) {
  return {
    name: draft.name.trim().toLowerCase(),
    address: draft.address.trim(),
    port: Number(draft.port),
    username: draft.username.trim(),
    keyId: draft.keyId,
    platform: draft.platform,
    tags: parseSshTags(draft.tags),
    notes: draft.notes,
    enabled: draft.enabled,
    ...(expectedRevision === undefined ? {} : { expectedRevision }),
  }
}

/** Changing either clears the pin on the server. */
export const sshDraftClearsPin = (host: SshHost, draft: SshHostDraft): boolean =>
  host.address !== draft.address.trim().replace(/^\[(.*)\]$/, '$1') || host.port !== Number(draft.port)

// Presentation ---------------------------------------------------------------------------------------------------------

export const sshPlatformLabels: Record<SshPlatform, string> = { linux: 'Linux', routeros: 'RouterOS', windows: 'Windows (OpenSSH)', other: 'Other' }

export const sshAlgorithmLabel = (algorithm: string): string =>
  algorithm === 'ssh-ed25519' ? 'Ed25519' : algorithm === 'ssh-rsa' ? 'RSA' : algorithm.startsWith('ecdsa-sha2-') ? `ECDSA ${algorithm.slice('ecdsa-sha2-'.length)}` : algorithm

/** The line to install on a host: the public key with the key's name as its comment. */
export const sshPublicKeyLine = (key: Pick<SshKey, 'publicKey' | 'name'>): string => `${key.publicKey} harness:${key.name}`

/** `restrict` turns off forwarding and the rest; `pty` allows a terminal for a person's own use of the key. */
export const sshAuthorizedKeysLine = (key: Pick<SshKey, 'publicKey' | 'name'>): string => `restrict,pty ${sshPublicKeyLine(key)}`

/** POSIX shell single quoting: the key's name is the person's own text. */
const shellQuote = (value: string): string => `'${value.replaceAll("'", `'\\''`)}'`

/** Appends the restricted line to the signed-in user's authorized_keys, creating it with the modes sshd requires. */
export const sshLinuxInstallCommands = (key: Pick<SshKey, 'publicKey' | 'name'>): string[] => [
  'mkdir -p ~/.ssh && chmod 700 ~/.ssh',
  `echo ${shellQuote(sshAuthorizedKeysLine(key))} >> ~/.ssh/authorized_keys`,
  'chmod 600 ~/.ssh/authorized_keys',
]

/** A file name RouterOS accepts for the uploaded public key. */
export const sshPublicKeyFileName = (key: Pick<SshKey, 'name'>): string =>
  `harness-${key.name.toLowerCase().replace(/[^a-z0-9._-]+/g, '-').replace(/^[-.]+|-+$/g, '') || 'key'}.pub`

/** The public host key file sshd serves for this algorithm, for `ssh-keygen -lf`. */
export const sshHostKeyFile = (algorithm: string): string =>
  algorithm === 'ssh-ed25519' ? 'ssh_host_ed25519_key.pub'
    : algorithm.startsWith('ecdsa-') ? 'ssh_host_ecdsa_key.pub'
      : algorithm === 'ssh-rsa' || algorithm.startsWith('rsa-sha2-') ? 'ssh_host_rsa_key.pub'
        : 'ssh_host_*_key.pub'

export function sshHostTarget(host: Pick<SshHost, 'username' | 'address' | 'port'>): string {
  return `${host.username}@${host.address.includes(':') ? `[${host.address}]` : host.address}:${host.port}`
}

export type SshTone = 'reachable' | 'checking' | 'unavailable'

export function sshHostStatus(host: SshHost): { label: string; tone: SshTone } {
  if (host.mismatch) return { label: 'Host key changed', tone: 'unavailable' }
  if (host.state === 'disabled') return { label: 'Disabled', tone: 'unavailable' }
  if (host.state === 'not_pinned') return { label: 'Host key not confirmed', tone: 'checking' }
  // Set up, but the last call or Test could not use it: say that instead of a green Ready beside "Key refused".
  if (host.lastStatus !== null && lastCheckFailures.has(host.lastStatus)) return { label: sshStatusLabel(host.lastStatus), tone: 'checking' }
  return { label: 'Ready', tone: 'reachable' }
}

/** Last results that mean the host itself could not be used. A timeout ran the command, and a missing execution
 * environment, a lost connection or a cancellation says nothing about the host. */
const lastCheckFailures: ReadonlySet<string> = new Set(['auth_refused', 'unreachable', 'ssh_failed', 'key_unavailable'])

const statusLabels: Record<string, string> = {
  ok: 'OK',
  timed_out: 'Timed out',
  unavailable: 'Unavailable',
  unreachable: 'Unreachable',
  host_key_changed: 'Host key changed',
  host_key_unconfirmed: 'Host key not confirmed',
  auth_refused: 'Key refused',
  ssh_failed: 'SSH failed',
  execution_unavailable: 'Execution environment unavailable',
  key_unavailable: 'Key unavailable',
  connection_lost: 'Connection lost',
  cancelled: 'Cancelled',
}

export const sshStatusLabel = (status: string): string => statusLabels[status] ?? status.replaceAll('_', ' ')
