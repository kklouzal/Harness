// A device's approved folders (Devices → device; docs/design/device-protections.md): the list, its revision and the
// client's copy of the server's folder rules. Apart from deviceProtections.ts, which every conversation snapshot needs.
import { isOneOf, isRecord } from './jsonValues.ts'

const approvedFolderOrigins = ['default', 'user', 'confirmation'] as const
export type ApprovedFolderOrigin = (typeof approvedFolderOrigins)[number]
export type ApprovedFolder = { path: string; createdBy: ApprovedFolderOrigin; createdAt: string }
export type DevicePathOs = 'windows' | 'linux' | 'macos'

/** A device's folders with what decides them: its reported OS and home (null until it reports them) and their defaults. */
export type DeviceApprovedFolders = {
  /** The path semantics of the reported OS: Windows, or POSIX (macOS keeps its own example path). */
  os: DevicePathOs | null
  home: string | null
  folders: ApprovedFolder[]
  /** `<home>/Harness` and the OS temp folders; empty while the OS or home is unknown. */
  defaults: string[]
  /** The most folders the device may have. */
  maxFolders: number
  /** The list's revision: a save names it (`expectedRevision`) and is refused when the list changed since. */
  revision: number
}

/** The server's bound on characters per folder path (DeviceApprovedFolders.MaxPathLength). */
const MAX_FOLDER_PATH = 1_024

export const approvedFoldersPath = (deviceId: string): string => `/api/devices/${encodeURIComponent(deviceId)}/approved-folders`

const folderPath = (value: unknown): value is string => typeof value === 'string' && value.length > 0 && value.length <= MAX_FOLDER_PATH

/** The server's path semantics for a reported OS (DeviceApprovedFolders.IsWindows): Windows in any case, else POSIX. */
const pathOs = (os: string): DevicePathOs => os.toLowerCase() === 'windows' ? 'windows' : os.toLowerCase() === 'macos' ? 'macos' : 'linux'

/** `GET`/`PUT /api/devices/{id}/approved-folders`: `{ deviceId, os, home, folders: [{ path, createdBy, createdAt }], defaults, maxFolders, revision }`. */
export function readApprovedFolders(value: unknown, deviceId: string): DeviceApprovedFolders {
  const invalid = (): never => { throw new Error('The approved folders could not be read.') }
  const body = isRecord(value) ? value : invalid()
  const maxFolders = body.maxFolders
  const revision = body.revision
  if (typeof revision !== 'number' || !Number.isSafeInteger(revision) || revision < 0) invalid()
  if (body.deviceId !== deviceId || !(body.os === null || typeof body.os === 'string' && body.os.length > 0)
      || !(body.home === null || folderPath(body.home)) || typeof maxFolders !== 'number' || !Number.isSafeInteger(maxFolders) || maxFolders < 1
      || !Array.isArray(body.folders) || body.folders.length > maxFolders
      || !Array.isArray(body.defaults) || !body.defaults.every(folderPath)) invalid()
  const folders = (body.folders as unknown[]).map((item): ApprovedFolder => {
    if (!isRecord(item) || !folderPath(item.path) || !isOneOf(approvedFolderOrigins, item.createdBy)
        || typeof item.createdAt !== 'string' || !Number.isFinite(Date.parse(item.createdAt))) invalid()
    const folder = item as { path: string; createdBy: ApprovedFolderOrigin; createdAt: string }
    return { path: folder.path, createdBy: folder.createdBy, createdAt: folder.createdAt }
  })
  return { os: body.os === null ? null : pathOs(body.os as string), home: body.home as string | null, folders, defaults: body.defaults as string[],
    maxFolders: maxFolders as number, revision: revision as number }
}

/** The `PUT` body: the whole list, saved only if it is still at the revision it was read at. */
export const approvedFoldersBody = (state: Pick<DeviceApprovedFolders, 'revision'>, folders: string[]): { expectedRevision: number; folders: string[] } =>
  ({ expectedRevision: state.revision, folders })

/**
 * What a refused save means for the editor: `stale` (409 `revision_conflict`) when the list changed since it was read,
 * so it is reloaded; or the server's message, naming the folder its field points at (400 `folders[i]`) when there is
 * one, and whether that folder is the one being added (`sent` is the list the PUT carried).
 */
export function approvedFoldersFailure(status: number, code: string | null, details: unknown, sent: readonly string[], adding: string | null):
  { stale: true } | { stale: false; message: string; atAddedFolder: boolean } | null {
  if (status === 409 && code === 'revision_conflict') return { stale: true }
  if (status !== 400 || !isRecord(details) || typeof details.error !== 'string' || typeof details.field !== 'string') return null
  const index = /^folders\[(\d+)\]$/.exec(details.field)
  const folder = index ? sent[Number(index[1])] : undefined
  if (folder === undefined) return { stale: false, message: details.error, atAddedFolder: false }
  return { stale: false, message: folder === adding ? details.error : `${folder}: ${details.error}`, atAddedFolder: folder === adding }
}

export const approvedFolderOriginLabels: Record<ApprovedFolderOrigin, string> = {
  default: 'Default',
  user: 'Added here',
  confirmation: 'Added from a confirmation',
}

/** The OS-specific example in the folder field's help. */
export const folderExample = (os: DevicePathOs): string =>
  os === 'windows' ? 'D:\\Projects' : os === 'macos' ? '/Users/you/Projects' : '/home/you/projects'

export type FolderCheck = { ok: true; path: string } | { ok: false; error: string }

const bad = (error: string): FolderCheck => ({ ok: false, error })

/**
 * Validates a folder typed for a device as the server does (DeviceApprovedFolders.Normalize), and returns it as the
 * server stores it: an absolute path in the device OS's syntax (a drive or UNC path on Windows, either separator),
 * without `.` or `..` parts, not a root, not the home folder itself and not already listed (Windows compares
 * case-insensitively, POSIX exactly). Surrounding spaces, repeated separators and a trailing one are dropped here
 * rather than refused, and Windows paths take backslashes.
 */
export function checkApprovedFolder(os: DevicePathOs | null, home: string | null, input: string, existing: readonly string[]): FolderCheck {
  if (os === null) return bad('This device has not reported its operating system yet; connect it once first.')
  const typed = input.trim()
  if (typed.length === 0) return bad('Enter a folder path.')
  if (typed.length > MAX_FOLDER_PATH) return bad(`Enter at most ${MAX_FOLDER_PATH.toLocaleString()} characters.`)
  // Control characters (NUL included) and unpaired surrogates are never part of a stored folder.
  if (/[\u0000-\u001f\u007f-\u009f]|[\uD800-\uDBFF](?![\uDC00-\uDFFF])|(?<![\uD800-\uDBFF])[\uDC00-\uDFFF]/.test(typed))
    return bad('The path contains a control character.')
  const windows = os === 'windows'
  let path: string
  let parts: string[]
  if (windows) {
    const slashed = typed.replaceAll('/', '\\')
    const unc = slashed.startsWith('\\\\')
    if (!unc && !/^[A-Za-z]:\\/.test(slashed)) return bad(`Enter an absolute path, such as ${folderExample(os)}.`)
    parts = (unc ? slashed.slice(2) : slashed).split('\\').filter(part => part.length > 0)
    path = `${unc ? '\\\\' : ''}${parts.join('\\')}`
    if (parts.length <= (unc ? 2 : 1)) return bad('A whole drive or network share cannot be an approved folder.')
  } else {
    if (!typed.startsWith('/')) return bad(`Enter an absolute path, such as ${folderExample(os)}.`)
    parts = typed.split('/').filter(part => part.length > 0)
    path = `/${parts.join('/')}`
    if (parts.length === 0) return bad('The root folder cannot be an approved folder.')
  }
  if (parts.some(part => part === '.' || part === '..')) return bad('Write the path without . or .. parts.')
  // Device path semantics: Windows compares case-insensitively and either separator, POSIX (macOS included) exactly.
  const key = (value: string) => windows ? value.replaceAll('/', '\\').replace(/\\+$/, '').toLowerCase() : value.replace(/\/+$/, '')
  if (home !== null && key(home) === key(path)) return bad('The home folder itself cannot be an approved folder; approve a folder inside it.')
  if (existing.some(folder => key(folder) === key(path))) return bad('This folder is already approved.')
  return { ok: true, path }
}
