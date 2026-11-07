// Device protections (docs/design/device-protections.md): the confirmation cards a conversation's snapshot
// carries while an agent waits for the owner, their answers, and a device's approved folders. Decoders are
// strict: a card the client cannot read exactly is refused with the field it failed on, never shown partially.
import { isOneOf, isRecord } from './jsonValues.ts'

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i
/** The server's bound on pending cards per conversation (as for MCP elicitations). */
export const MAX_DEVICE_CONFIRMATIONS = 8
// The server's bounds on one card (DeviceConfirmationFinding): its text is bounded in characters, which this
// checks generously in UTF-16 code units.
const MAX_FINDINGS = 8
const MAX_TARGETS = 4
const MAX_CHOICES = 8
const MAX_TEXT = 4_096

export const deviceActionKinds = ['delete_outside_folders', 'catastrophic', 'protected_path'] as const
export type DeviceActionKind = (typeof deviceActionKinds)[number]

export const deviceConfirmationDecisions = ['once', 'conversation', 'folder', 'decline'] as const
export type DeviceConfirmationDecision = (typeof deviceConfirmationDecisions)[number]

export const deviceConfirmationStatuses = ['approved_once', 'approved_conversation', 'approved_folder', 'declined'] as const
export type DeviceConfirmationStatus = (typeof deviceConfirmationStatuses)[number]

/** One reason a device call needs the owner (the classifier's DeviceActionFinding, bounded for display). */
export type DeviceActionFinding = {
  kind: DeviceActionKind
  /** One short sentence for the user and the model. */
  reason: string
  /** Resolved device paths, or the text that could not be resolved. */
  targets: string[]
  /** delete_outside_folders only: ancestors shallowest to deepest, never a root or the home folder; may be empty. */
  folderChoices: string[]
}

/** A pending confirmation as the conversation snapshot lists it: one card per device call, listing every finding. */
export type DeviceConfirmation = {
  id: string
  runId: string
  toolExecutionId: string
  toolName: string
  deviceId: string
  /** The device's node name. */
  node: string
  /** The command or path, bounded by the server. */
  summary: string
  findings: DeviceActionFinding[]
  /** A catastrophic or protected-path finding: only Approve once and Deny. */
  onceOnly: boolean
  /** What the card offers, in order: once, then conversation and folder when offered, then decline. */
  decisions: DeviceConfirmationDecision[]
  /** The folders the `folder` decision may add: each finding's choices, shallowest first. Empty without `folder`. */
  folderChoices: string[]
  createdAt: string
  expiresAt: string
}

function fail(path: string): never {
  throw new Error(`Invalid device confirmation: ${path}.`)
}
const record = (value: unknown, path: string): Record<string, unknown> => isRecord(value) ? value : fail(path)
const text = (value: unknown, path: string): string =>
  typeof value === 'string' && value.length > 0 && value.length <= MAX_TEXT ? value : fail(path)
const id = (value: unknown, path: string): string => typeof value === 'string' && UUID.test(value) ? value : fail(path)
const timestamp = (value: unknown, path: string): string =>
  typeof value === 'string' && Number.isFinite(Date.parse(value)) ? value : fail(path)
const texts = (value: unknown, maximum: number, path: string): string[] =>
  Array.isArray(value) && value.length <= maximum ? value.map((item, index) => text(item, `${path}[${index}]`)) : fail(path)

function readFinding(value: unknown, path: string): DeviceActionFinding {
  const f = record(value, path)
  const kind = isOneOf(deviceActionKinds, f.kind) ? f.kind : fail(`${path}.kind`)
  const folderChoices = texts(f.folderChoices, MAX_CHOICES, `${path}.folderChoices`)
  if (kind !== 'delete_outside_folders' && folderChoices.length > 0) fail(`${path}.folderChoices`)
  return { kind, reason: text(f.reason, `${path}.reason`), targets: texts(f.targets, MAX_TARGETS, `${path}.targets`), folderChoices }
}

export function readDeviceConfirmation(value: unknown, path = 'deviceConfirmation'): DeviceConfirmation {
  const c = record(value, path)
  const findings = Array.isArray(c.findings) && c.findings.length > 0 && c.findings.length <= MAX_FINDINGS
    ? c.findings.map((item, index) => readFinding(item, `${path}.findings[${index}]`)) : fail(`${path}.findings`)
  const onceOnly = typeof c.onceOnly === 'boolean' ? c.onceOnly : fail(`${path}.onceOnly`)
  const folderChoices = texts(c.folderChoices, MAX_FINDINGS * MAX_CHOICES, `${path}.folderChoices`)
  // Once and decline always, in the server's order; the scopes never on a once-only card, and folder exactly with choices.
  const decisions = Array.isArray(c.decisions) && c.decisions.every(item => isOneOf(deviceConfirmationDecisions, item))
    ? c.decisions as DeviceConfirmationDecision[] : fail(`${path}.decisions`)
  const expected = deviceConfirmationDecisions.filter(decision => decisions.includes(decision))
  if (decisions.length !== expected.length || decisions.some((decision, index) => decision !== expected[index])
      || !decisions.includes('once') || !decisions.includes('decline')
      || onceOnly && decisions.length !== 2 || decisions.includes('folder') !== folderChoices.length > 0) fail(`${path}.decisions`)
  return {
    id: id(c.id, `${path}.id`),
    runId: id(c.runId, `${path}.runId`),
    toolExecutionId: id(c.toolExecutionId, `${path}.toolExecutionId`),
    toolName: text(c.toolName, `${path}.toolName`),
    deviceId: id(c.deviceId, `${path}.deviceId`),
    node: text(c.node, `${path}.node`),
    summary: text(c.summary, `${path}.summary`),
    findings, onceOnly, decisions, folderChoices,
    createdAt: timestamp(c.createdAt, `${path}.createdAt`),
    expiresAt: timestamp(c.expiresAt, `${path}.expiresAt`),
  }
}

/** The snapshot's `deviceConfirmations`: pending cards only, 1–8 (the section is omitted when none is pending), each once. */
export function readDeviceConfirmations(value: unknown): DeviceConfirmation[] {
  if (!Array.isArray(value) || value.length === 0 || value.length > MAX_DEVICE_CONFIRMATIONS) fail('deviceConfirmations')
  const items = value.map((item, index) => readDeviceConfirmation(item, `deviceConfirmations[${index}]`))
  if (new Set(items.map(item => item.id)).size !== items.length) fail('deviceConfirmations (duplicate id)')
  return items
}

/** Snapshot-decoder form of readDeviceConfirmations (appState.isConversationState). */
export function isDeviceConfirmationList(value: unknown): value is DeviceConfirmation[] {
  try { readDeviceConfirmations(value); return true } catch { return false }
}

const answerStatus: Record<DeviceConfirmationDecision, DeviceConfirmationStatus> = {
  once: 'approved_once', conversation: 'approved_conversation', folder: 'approved_folder', decline: 'declined',
}

/** `200 { id, status }` of an answer: the card it answered, settled as asked. */
export function readDeviceConfirmationAnswer(value: unknown, confirmationId: string, decision: DeviceConfirmationDecision): DeviceConfirmationStatus {
  const body = record(value, 'body')
  if (body.id !== confirmationId) fail('id')
  return body.status === answerStatus[decision] ? answerStatus[decision] : fail('status')
}

export const deviceConfirmationPath = (conversationId: string, confirmationId: string): string =>
  `/api/conversations/${encodeURIComponent(conversationId)}/device-confirmations/${encodeURIComponent(confirmationId)}`

/** The answer body: a folder only with the `folder` decision. */
export const deviceConfirmationBody = (decision: DeviceConfirmationDecision, folder: string | null):
  { decision: DeviceConfirmationDecision; folder?: string } => decision === 'folder' && folder !== null ? { decision, folder } : { decision }

/** What the card offers beyond Approve once and Deny. */
export type DeviceConfirmationScopes = {
  /** Approve for this conversation. */
  conversation: boolean
  /** Add folder: the depth choices, shallowest to deepest; empty when the card does not offer it. */
  folderChoices: string[]
}

/** The scopes a card offers, as the server decided them (`decisions`): none on a once-only card. */
export const deviceConfirmationScopes = (card: Pick<DeviceConfirmation, 'decisions' | 'folderChoices'>): DeviceConfirmationScopes => ({
  conversation: card.decisions.includes('conversation'),
  folderChoices: card.decisions.includes('folder') ? card.folderChoices : [],
})

/**
 * What Approve for this conversation grants: each finding's deepest folder choice, as the server's ConversationGrant takes it.
 * Shown on the card, so the owner sees which folders later deletes may run in without asking.
 */
export const conversationGrantFolders = (card: Pick<DeviceConfirmation, 'findings'>): string[] =>
  [...new Set(card.findings.flatMap(finding => finding.folderChoices.slice(-1)))]

/** The preselected depth: the deepest offered folder, which approves the least. */
export const defaultFolderChoice = (choices: readonly string[]): string | null => choices.at(-1) ?? null

export const deviceActionKindLabels: Record<DeviceActionKind, string> = {
  delete_outside_folders: 'Delete outside approved folders',
  catastrophic: 'Could break the system',
  protected_path: 'Write to a protected file',
}

/** The card's headline: the most serious kind the call carries. */
export function deviceConfirmationHeadline(card: Pick<DeviceConfirmation, 'findings'>): DeviceActionKind {
  const kinds = new Set(card.findings.map(finding => finding.kind))
  return kinds.has('catastrophic') ? 'catastrophic' : kinds.has('protected_path') ? 'protected_path' : 'delete_outside_folders'
}

export const deviceConfirmationStatusLabels: Record<DeviceConfirmationStatus, string> = {
  approved_once: 'Approved once',
  approved_conversation: 'Approved for this conversation',
  approved_folder: 'Folder added and approved',
  declined: 'Denied; nothing was run',
}

// ---- Approved folders (Devices → device) ----

export const approvedFolderOrigins = ['default', 'user', 'confirmation'] as const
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
export const MAX_FOLDER_PATH = 1_024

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
