import { ApiError } from './appApi.ts'

// The remote project storage contract as the web enforces it before a request (docs/remote-storage.md
// "Settings and validation"). The grammar, bounds, option allowlists and the options Harness always
// sets mirror src/Harness.StorageContracts/RemoteStorage.cs, so a hint shown here is the server's
// own refusal; the server validates again and stays authoritative (its field errors map back to the
// same inputs through storageErrorField).

export type RemoteStorageKind = 'nfs' | 'smb'
export type StorageChoice = 'local' | RemoteStorageKind

/** RemoteStorageValidation bounds. */
export const MAX_STORAGE_PATH_LENGTH = 1024
const MAX_STORAGE_COMPONENT_LENGTH = 255
export const MAX_SHARE_LENGTH = 80
export const MAX_SERVER_LENGTH = 253
const MAX_SMB_USERNAME_LENGTH = 256
const MAX_SMB_PASSWORD_LENGTH = 512
export const MAX_STORAGE_OPTIONS = 16
export const MAX_STORAGE_OPTION_LENGTH = 64
/** The fixed workspace identity (server, execution container and agent commands all run as 1654). */
const WORKSPACE_UID = 1654

export const nfsVersions = ['4.2', '4.1', '3'] as const
/** `3.11` is the same dialect as `3.1.1`; the form offers one spelling. */
export const smbVersions = ['3.1.1', '3', '3.02', '3.0'] as const
export const smbCacheModes = ['strict', 'none', 'singleclient'] as const

/** An integer option's range and the value Harness uses when it is not given. */
export type IntegerOption = { minimum: number; maximum: number; fallback: number | null }
export const nfsIntegerOptions = {
  timeo: { minimum: 10, maximum: 600, fallback: 100 },
  retrans: { minimum: 1, maximum: 10, fallback: 3 },
  nconnect: { minimum: 1, maximum: 16, fallback: null },
} as const satisfies Record<string, IntegerOption>
export const smbEchoInterval: IntegerOption = { minimum: 5, maximum: 120, fallback: 15 }
export const DEFAULT_SMB_MODE = '0770'

/** What Harness always adds to the mount, whatever the user chose (shown read-only). */
export function forcedStorageOptions(kind: RemoteStorageKind, nfsVersion: string = nfsVersions[0]): string[] {
  return kind === 'nfs'
    ? ['hard', 'proto=tcp', 'retry=0', ...nfsVersion === '3' ? ['nolock'] : [], 'nosuid', 'nodev']
    : ['mfsymlinks', `uid=${WORKSPACE_UID}`, `gid=${WORKSPACE_UID}`, 'nosuid', 'nodev']
}

export type StorageDraft = {
  kind: StorageChoice
  server: string
  export: string
  share: string
  subdirectory: string
  /** '' is Harness's default for each option, which is then not sent. */
  nfs: { vers: '' | typeof nfsVersions[number]; timeo: string; retrans: string; nconnect: string }
  smb: { vers: '' | typeof smbVersions[number]; seal: boolean; fileMode: string; dirMode: string; cache: '' | typeof smbCacheModes[number]; echoInterval: string }
  /** Write-only: sent once with the creation request and never shown again. */
  username: string
  password: string
  domain: string
}

export const emptyStorageDraft = (): StorageDraft => ({
  kind: 'local', server: '', export: '', share: '', subdirectory: '',
  nfs: { vers: '', timeo: '', retrans: '', nconnect: '' },
  smb: { vers: '', seal: false, fileMode: '', dirMode: '', cache: '', echoInterval: '' },
  username: '', password: '', domain: '',
})

/** The inputs a storage error belongs to: the server's `storage.<field>` names plus one per typed option. */
export type StorageField = 'kind' | 'server' | 'export' | 'share' | 'subdirectory' | 'options' | 'credential'
  | 'credential.username' | 'credential.password' | 'credential.domain'
  | 'option.timeo' | 'option.retrans' | 'option.nconnect' | 'option.file_mode' | 'option.dir_mode' | 'option.echo_interval'
export type StorageErrors = Partial<Record<StorageField, string>>

const serverFields: readonly StorageField[] = ['kind', 'server', 'export', 'share', 'subdirectory', 'options', 'credential',
  'credential.username', 'credential.password', 'credential.domain']

/** A `400 { error, field: "storage.<field>" }` (or `storageCredential` on PUT, reported the same way) as the input it names. */
export function storageErrorField(failure: unknown): StorageField | null {
  if (!(failure instanceof ApiError) || failure.status !== 400 || typeof failure.details !== 'object' || failure.details === null) return null
  const field = (failure.details as { field?: unknown }).field
  if (typeof field !== 'string' || !field.startsWith('storage.')) return null
  const name = field.slice('storage.'.length)
  // `credential.action` and `settings` name the request shape, not an input.
  return (serverFields as readonly string[]).includes(name) ? name as StorageField : null
}

// Field grammar (RemoteStorageValidation) ----------------------------------------------------

const SERVER_MESSAGE = 'Server must be a DNS hostname or an IPv4/IPv6 address (no port, user, path or spaces).'
const COMPONENT_MESSAGE = 'Path components must be 1-255 letters, digits, ‘.’, ‘-’, ‘_’, ‘~’ or ‘+’, separated by single ‘/’, without ‘.’ or ‘..’.'
const component = /^[A-Za-z0-9._~+-]+$/

/** RemoteStorageAddressPolicy.Refusal's fixed classes (the node addresses and denied networks are known only to the server). */
const addressClassMessage = (address: string, fixedClass: string) =>
  `Server address ${address} is ${fixedClass}; a project share must be on another host on the network.`

/** The server's NormalizeServer and its fixed address classes: null when valid for `kind`, otherwise the refusal. */
export function serverError(value: string, kind: RemoteStorageKind): string | null {
  if (value.length === 0) return 'Enter the file server’s hostname or IP address.'
  if (value.length > MAX_SERVER_LENGTH + 2 || !/^[A-Za-z0-9.:[\]-]+$/.test(value)) return SERVER_MESSAGE
  if (value.includes(':')) {
    const literal = value.startsWith('[') && value.endsWith(']') ? value.slice(1, -1) : value
    if (literal.includes('[') || literal.includes(']')) return SERVER_MESSAGE
    // The URL parser is the platform's IPv6 grammar; it canonicalises the address it accepts.
    let canonical: string
    try { canonical = new URL(`http://[${literal}]/`).hostname.slice(1, -1) } catch { return SERVER_MESSAGE }
    const fixedClass = canonical === '::' ? 'an unspecified address' : canonical === '::1' ? 'a loopback address'
      : /^fe[89ab][0-9a-f]:/.test(canonical) ? 'a link-local address' : /^ff[0-9a-f]{2}:/.test(canonical) ? 'a multicast address' : null
    if (fixedClass) return addressClassMessage(canonical, fixedClass)
    return kind === 'smb' ? 'Use a hostname or IPv4 address for an SMB server; IPv6 literals are not supported for SMB.' : null
  }
  if (value.includes('[') || value.includes(']') || value.length > MAX_SERVER_LENGTH) return SERVER_MESSAGE
  if (/^[0-9.]+$/.test(value)) {
    // Exactly four canonical decimal octets: resolvers also accept "10.1" or octal "010.0.0.1".
    const octets = value.split('.')
    if (octets.length !== 4 || octets.some(octet => octet.length < 1 || octet.length > 3 || octet.length > 1 && octet[0] === '0' || Number(octet) > 255))
      return SERVER_MESSAGE
    const first = Number(octets[0])
    const fixedClass = first === 0 ? 'an unspecified address' : first === 127 ? 'a loopback address'
      : first === 169 && Number(octets[1]) === 254 ? 'a link-local address' : first >= 224 && first <= 239 ? 'a multicast address'
        : value === '255.255.255.255' ? 'the broadcast address' : null
    return fixedClass ? addressClassMessage(value, fixedClass) : null
  }
  const labels = value.toLowerCase().split('.')
  if (labels.some(label => label.length < 1 || label.length > 63 || label.startsWith('-') || label.endsWith('-'))
    || /^[0-9]+$/.test(labels.at(-1)!)) return SERVER_MESSAGE
  return null
}

function componentsError(path: string): string | null {
  return path.split('/').every(part => part.length >= 1 && part.length <= MAX_STORAGE_COMPONENT_LENGTH && part !== '.' && part !== '..'
    && component.test(part)) ? null : COMPONENT_MESSAGE
}

export function exportError(value: string): string | null {
  if (value === '') return 'An NFS project needs an export path such as /srv/exports/code.'
  if (value === '/') return null
  if (value.length > MAX_STORAGE_PATH_LENGTH || !value.startsWith('/')) return 'NFS export must be an absolute path such as /srv/exports/code.'
  return componentsError(value.slice(1))
}

export function shareError(value: string): string | null {
  return value.length >= 1 && value.length <= MAX_SHARE_LENGTH && value !== '.' && value !== '..' && /^[A-Za-z0-9._$-]+$/.test(value) ? null
    : `SMB share must be one name of 1-${MAX_SHARE_LENGTH} letters, digits, ‘.’, ‘-’, ‘_’ or ‘$’ (subfolders go in the subdirectory field).`
}

/** '' is no subdirectory (the export or share root). */
export function subdirectoryError(value: string): string | null {
  if (value === '') return null
  if (value.length > MAX_STORAGE_PATH_LENGTH || value.startsWith('/'))
    return 'Subdirectory must be a relative path such as team/project; leave it empty to use the share root.'
  return componentsError(value)
}

export function usernameError(value: string): string | null {
  return value.length >= 1 && value.length <= MAX_SMB_USERNAME_LENGTH && value.trim() === value
    // eslint-disable-next-line no-control-regex
    && !/[\u0000-\u001f\u007f-\u009f,%/\\=]/.test(value) ? null
    : `SMB username must be 1-${MAX_SMB_USERNAME_LENGTH} characters without control characters, spaces at either end, or , % / \\ = (put the domain in the domain field).`
}

export function passwordError(value: string): string | null {
  return value.length >= 1 && value.length <= MAX_SMB_PASSWORD_LENGTH && !/[\n\r\0]/.test(value) ? null
    : `SMB password must be 1-${MAX_SMB_PASSWORD_LENGTH} characters without line breaks or NUL.`
}

/** '' is no domain. */
export function domainError(value: string): string | null {
  return value === '' || value.length <= MAX_STORAGE_COMPONENT_LENGTH && /^[A-Za-z0-9._-]+$/.test(value) ? null
    : 'SMB domain must be 1-255 letters, digits, ‘.’, ‘-’ or ‘_’ when given.'
}

/** The server's Integer option grammar: 1-4 digits without a leading zero, inside the range. */
function integerError(value: string, name: string, option: IntegerOption): string | null {
  if (value === '') return null
  const number = /^[1-9][0-9]{0,3}$|^0$/.test(value) ? Number(value) : -1
  return number >= option.minimum && number <= option.maximum ? null
    : `Mount option “${name}” must be an integer from ${option.minimum} to ${option.maximum}.`
}

/** The server's Mode grammar: four octal digits giving the workspace user `ownerBits`. */
function modeError(value: string, name: string, ownerBits: number, meaning: string): string | null {
  if (value === '') return null
  if (!/^0[0-7]{3}$/.test(value)) return `Mount option “${name}” must be an octal mode such as ${DEFAULT_SMB_MODE}.`
  return (Number(value[1]) & ownerBits) === ownerBits ? null : `Mount option “${name}” must give the workspace user ${meaning} access.`
}

/** Every field error of the draft (empty when valid or local); fields are trimmed as the request sends them. */
export function storageDraftErrors(draft: StorageDraft): StorageErrors {
  const errors: StorageErrors = {}
  if (draft.kind === 'local') return errors
  const put = (field: StorageField, message: string | null) => { if (message !== null) errors[field] = message }
  put('server', serverError(draft.server.trim(), draft.kind))
  if (draft.kind === 'nfs') put('export', exportError(draft.export.trim()))
  else put('share', shareError(draft.share.trim()))
  put('subdirectory', subdirectoryError(draft.subdirectory.trim()))
  if (draft.kind === 'nfs') {
    for (const [name, option] of Object.entries(nfsIntegerOptions))
      put(`option.${name}` as StorageField, integerError(draft.nfs[name as keyof typeof nfsIntegerOptions].trim(), name, option))
  } else {
    put('option.file_mode', modeError(draft.smb.fileMode.trim(), 'file_mode', 6, 'read and write'))
    put('option.dir_mode', modeError(draft.smb.dirMode.trim(), 'dir_mode', 7, 'read, write and search'))
    put('option.echo_interval', integerError(draft.smb.echoInterval.trim(), 'echo_interval', smbEchoInterval))
    Object.assign(errors, credentialDraftErrors(draft))
  }
  return errors
}

/** The draft's mount options: only what differs from Harness's defaults, in the server's option grammar. */
export function storageOptions(draft: StorageDraft): string[] {
  const options: string[] = []
  const add = (name: string, value: string) => { if (value !== '') options.push(`${name}=${value}`) }
  if (draft.kind === 'nfs') {
    add('vers', draft.nfs.vers)
    add('timeo', draft.nfs.timeo.trim())
    add('retrans', draft.nfs.retrans.trim())
    add('nconnect', draft.nfs.nconnect.trim())
  } else if (draft.kind === 'smb') {
    add('vers', draft.smb.vers)
    if (draft.smb.seal) options.push('seal')
    add('file_mode', draft.smb.fileMode.trim())
    add('dir_mode', draft.smb.dirMode.trim())
    add('cache', draft.smb.cache)
    add('echo_interval', draft.smb.echoInterval.trim())
  }
  return options
}

export class StorageDraftError extends Error {
  readonly field: StorageField
  constructor(field: StorageField, message: string) {
    super(message)
    this.field = field
  }
}

export type StorageRequest = {
  kind: RemoteStorageKind
  server: string
  export?: string
  share?: string
  subdirectory?: string
  options?: string[]
  credential?: { username: string; password: string; domain?: string }
}

/** The `storage` member of POST /api/projects; undefined for the workspace disk. Throws the first field error. */
export function storageRequestBody(draft: StorageDraft): StorageRequest | undefined {
  if (draft.kind === 'local') return undefined
  const first = Object.entries(storageDraftErrors(draft))[0]
  if (first) throw new StorageDraftError(first[0] as StorageField, first[1])
  const body: StorageRequest = { kind: draft.kind, server: draft.server.trim() }
  if (draft.kind === 'nfs') body.export = draft.export.trim()
  else body.share = draft.share.trim()
  const subdirectory = draft.subdirectory.trim()
  if (subdirectory !== '') body.subdirectory = subdirectory
  const options = storageOptions(draft)
  if (options.length > 0) body.options = options
  if (draft.kind === 'smb') body.credential = credentialFields(draft)
  return body
}

export type CredentialDraft = { username: string; password: string; domain: string }

export function credentialDraftErrors(draft: CredentialDraft): StorageErrors {
  const errors: StorageErrors = {}
  const username = usernameError(draft.username)
  const password = passwordError(draft.password)
  const domain = domainError(draft.domain.trim())
  if (username) errors['credential.username'] = username
  if (password) errors['credential.password'] = password
  if (domain) errors['credential.domain'] = domain
  return errors
}

/** The credential as both requests send it: the password and username untrimmed, an empty domain omitted. */
function credentialFields(draft: CredentialDraft): { username: string; password: string; domain?: string } {
  const domain = draft.domain.trim()
  return { username: draft.username, password: draft.password, ...domain === '' ? {} : { domain } }
}

/** `storageCredential` of PUT /api/projects/{id}: replaces the SMB credential (write-only). */
export function storageCredentialBody(draft: CredentialDraft) {
  const first = Object.entries(credentialDraftErrors(draft))[0]
  if (first) throw new StorageDraftError(first[0] as StorageField, first[1])
  return { action: 'replace' as const, ...credentialFields(draft) }
}

// Presentation --------------------------------------------------------------------------------

export const storageChoiceLabel: Record<StorageChoice, string> = { local: 'This server', nfs: 'NFS share', smb: 'SMB share' }

/** The known differences before creation (the API reports the probed ones for a created project). */
export function expectedStorageDifferences(kind: RemoteStorageKind): string[] {
  return [
    'Hard links cannot cross between local storage and the share, so package managers copy instead of linking from outside it.',
    ...kind === 'smb'
      ? ['Symbolic links are stored as mfsymlinks files, and every file has the same mode and owner: git ignores executable bits (core.filemode=false), and Samba and Windows shares are usually case-insensitive.']
      : ['NFSv3 keeps byte-range locks on the Harness node only: do not let other machines write a v3 export.'],
    'If the share stops answering, the project goes offline: runs, rewinds, git and pull-request actions are refused until it answers again. Nothing falls back to local storage.',
  ]
}

/** The 503 every project route returns while the project's share is offline (and the upstream routes' own code). */
export function isStorageOffline(failure: unknown): failure is ApiError {
  return failure instanceof ApiError && failure.status === 503
    && (failure.code === 'project_storage_offline' || failure.code === 'storage_offline')
}
