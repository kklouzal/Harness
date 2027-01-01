import { interactiveTerminalStatuses, type InteractiveTerminalStatus } from './interactiveTerminal.ts'
import { ApiError } from './appApi.ts'
import { isOneOf, isRecord, isUuid } from './jsonValues.ts'
import {
  emptyStorageDraft, MAX_SERVER_LENGTH, MAX_SHARE_LENGTH, MAX_STORAGE_OPTION_LENGTH, MAX_STORAGE_OPTIONS, MAX_STORAGE_PATH_LENGTH,
  storageRequestBody, type RemoteStorageKind, type StorageDraft,
} from './remoteStorage.ts'

// Strict decoders and request bodies for the coding-projects API (docs/api.md "Coding
// projects" and "Projects: GitHub upstream and pull requests"). Every decoder copies only the
// documented fields and throws on any shape, enum or bound the server cannot produce, so a
// changed contract fails visibly instead of rendering partial state.

const shaPattern = /^[0-9a-f]{40}$/
/** Coding conversation branches (CodingStore: `harness/<slug>`; an isolated subagent's `harness/sub/<stem>/<handle>`). */
const branchPattern = /^harness\/(?:[a-z0-9][a-z0-9-]{0,62}|sub\/[a-z0-9][a-z0-9-]{0,62}\/[a-z][a-z0-9-]{0,22}[0-9])$/
/** A project's default branch (CodingSchema.IsValidDefaultBranch). */
const DEFAULT_BRANCH_PATTERN = /^[A-Za-z0-9][A-Za-z0-9._-]{0,62}$/
/** CodingSchema.IsValidDefaultBranch: the pattern, and not `*.lock`, `..`, `HEAD` or `harness` (the conversation branches' namespace). */
const isDefaultBranchName = (name: string) => isStoredDefaultBranch(name) && name.toLowerCase() !== 'harness'
/** What a stored project may carry (a project created before `harness` was refused still lists). */
const isStoredDefaultBranch = (name: string) =>
  DEFAULT_BRANCH_PATTERN.test(name) && !name.endsWith('.lock') && !name.includes('..') && name !== 'HEAD'
const defaultBranchError = 'The default branch must be a simple branch name: letters, digits, “.”, “_” and “-”, at most 63 characters, and not “harness” (conversation branches live under it).'
const codePattern = /^[a-z][a-z_]{0,63}$/
/** The only upstream address form the server accepts (GitHubRepository.TryParse). */
const githubUrl = /^https:\/\/github\.com\/[A-Za-z0-9](?:[A-Za-z0-9]|-(?=[A-Za-z0-9])){0,38}\/[A-Za-z0-9._-]{1,100}?(?:\.git)?$/i

/** CodingSchema.MaximumProjectNameLength. */
export const MAX_PROJECT_NAME_LENGTH = 100
/** CodingEndpoints.MaxTitleLength. */
export const MAX_CODING_TITLE_LENGTH = 200
/** GitTools.MaxMaxBytes: the largest patch the diff endpoints return. */
export const MAX_DIFF_BYTES = 128 * 1024
/** ProjectImport.MaximumSourcePathLength is enforced by the server; the UI bounds the field. */
export const MAX_IMPORT_PATH_LENGTH = 1024
/** CodingEndpoints quota bounds (1 MiB to 1 PiB). */
const MIN_SOFT_QUOTA_BYTES = 1024 * 1024
const MAX_SOFT_QUOTA_BYTES = 2 ** 50

const isId = isUuid
const optionalId = (value: unknown): value is string | null => value === null || isId(value)
const isSha = (value: unknown): value is string => typeof value === 'string' && shaPattern.test(value)
const optionalSha = (value: unknown): value is string | null => value === null || isSha(value)
const isTimestamp = (value: unknown): value is string =>
  typeof value === 'string' && value.length <= 40 && Number.isFinite(Date.parse(value))
const optionalTimestamp = (value: unknown): value is string | null => value === null || isTimestamp(value)
const optionalPlace = (value: unknown): value is number | null | undefined => value === undefined || value === null || Number.isSafeInteger(value)
const isCount = (value: unknown): value is number => Number.isSafeInteger(value) && (value as number) >= 0
const isRevision = (value: unknown): value is number => Number.isSafeInteger(value) && (value as number) >= 1
const isText = (value: unknown, maximum: number): value is string =>
  typeof value === 'string' && value.length >= 1 && value.length <= maximum
const optionalText = (value: unknown, maximum: number): value is string | null => value === null || isText(value, maximum)
const isStrings = (value: unknown, maximum: number): value is string[] =>
  Array.isArray(value) && value.length <= maximum && value.every(item => typeof item === 'string')

function invalid(label: string): never {
  throw new Error(`${label} returned invalid data.`)
}

function list<T>(value: unknown, decode: (item: unknown) => T, label: string, identify?: (item: T) => string): T[] {
  if (!Array.isArray(value)) invalid(label)
  const items = value.map(decode)
  if (identify && new Set(items.map(identify)).size !== items.length) invalid(label)
  return items
}

// Projects -----------------------------------------------------------------------------------

/** Where a project lives: the workspace disk or a remote share (docs/remote-storage.md). Fixed at creation. */
const storageKinds = ['local', 'nfs', 'smb'] as const
export type StorageKind = typeof storageKinds[number]

/** The non-secret share settings of a remote project, as the user entered them (`options` are only the user's). */
export type RemoteStorageSettings = {
  kind: RemoteStorageKind
  server: string
  export: string | null
  share: string | null
  subdirectory: string | null
  options: string[]
}

/** RemoteStorageSettings in its wire form; null for a local project. `kind` must be the project's storage kind. */
function decodeStorageSettings(value: unknown, kind: StorageKind, label: string): RemoteStorageSettings | null {
  if (kind === 'local') {
    if (value !== null) invalid(label)
    return null
  }
  if (!isRecord(value) || value.kind !== kind || !isText(value.server, 255) || !optionalText(value.subdirectory, MAX_STORAGE_PATH_LENGTH)
    || !(kind === 'nfs' ? isText(value.export, MAX_STORAGE_PATH_LENGTH) && value.share === null
      : isText(value.share, MAX_SHARE_LENGTH) && value.export === null)
    || !isStrings(value.options, MAX_STORAGE_OPTIONS) || !value.options.every(option => isText(option, MAX_STORAGE_OPTION_LENGTH))) invalid(label)
  return { kind, server: value.server, export: value.export as string | null, share: value.share as string | null,
    subdirectory: value.subdirectory, options: [...value.options] }
}

export type CodingProject = {
  id: string
  name: string
  defaultBranch: string
  defaultAgentId: string | null
  defaultProviderId: string | null
  defaultModel: string | null
  storageKind: StorageKind
  /** Null on the workspace disk. */
  storage: RemoteStorageSettings | null
  state: 'creating' | 'ready'
  mainCommit: string | null
  softQuotaBytes: number
  language: ProjectLanguage
  revision: number
  createdAt: string
  updatedAt: string
  /** From the project list only: how many conversations it has, and when one was last active. Null when it has none, and
   * in the answer to a single-project request. */
  conversationCount: number | null
  lastActivityAt: string | null
  /** Its place among the projects, from the project list only and while that has the person's own order (listOrder.ts). */
  position: number | null
}

/** docs/language-packs.md#project-settings: `packs` null = every installed pack; `formatOnEdit`
 * null = the repository's .harness/format.json decides. */
export type ProjectLanguage = { packs: string[] | null; formatOnEdit: boolean | null }
const MAX_PROJECT_LANGUAGE_PACKS = 16
/** Server manifest identifier rule (LanguagePackManifest.IdentifierPattern); ids are also URL path segments. */
export const LANGUAGE_PACK_ID_PATTERN = /^[a-z][a-z0-9-]{0,31}$/

function decodeProjectLanguage(value: unknown): ProjectLanguage | null {
  if (!isRecord(value) || !(value.formatOnEdit === null || typeof value.formatOnEdit === 'boolean')) return null
  const packs = value.packs
  if (packs === null) return { packs: null, formatOnEdit: value.formatOnEdit }
  if (!Array.isArray(packs) || packs.length > MAX_PROJECT_LANGUAGE_PACKS || new Set(packs).size !== packs.length
    || !packs.every(id => typeof id === 'string' && LANGUAGE_PACK_ID_PATTERN.test(id))) return null
  return { packs: [...packs as string[]], formatOnEdit: value.formatOnEdit }
}

export function decodeProject(value: unknown): CodingProject {
  const label = 'The project'
  const language = isRecord(value) ? decodeProjectLanguage(value.language) : null
  if (!isRecord(value) || language === null || !isId(value.id) || !isText(value.name, MAX_PROJECT_NAME_LENGTH)
    || typeof value.defaultBranch !== 'string' || !isStoredDefaultBranch(value.defaultBranch)
    || !optionalId(value.defaultAgentId) || !optionalId(value.defaultProviderId) || !optionalText(value.defaultModel, 500)
    || (value.defaultModel !== null && value.defaultProviderId === null)
    || !isOneOf(storageKinds, value.storageKind) || !isOneOf(['creating', 'ready'] as const, value.state)
    || !optionalSha(value.mainCommit) || (value.state === 'ready') !== (value.mainCommit !== null)
    || !Number.isSafeInteger(value.softQuotaBytes) || (value.softQuotaBytes as number) <= 0
    || !Number.isSafeInteger(value.revision) || (value.revision as number) < 1
    || !isTimestamp(value.createdAt) || !isTimestamp(value.updatedAt)
    || !(value.conversationCount === undefined || value.conversationCount === null || isCount(value.conversationCount))
    || !(value.lastActivityAt === undefined || optionalTimestamp(value.lastActivityAt)) || !optionalPlace(value.position)) invalid(label)
  return {
    id: value.id, name: value.name, defaultBranch: value.defaultBranch, defaultAgentId: value.defaultAgentId,
    defaultProviderId: value.defaultProviderId, defaultModel: value.defaultModel, storageKind: value.storageKind,
    storage: decodeStorageSettings(value.storage, value.storageKind, label),
    state: value.state, mainCommit: value.mainCommit, softQuotaBytes: value.softQuotaBytes as number, language,
    revision: value.revision as number, createdAt: value.createdAt, updatedAt: value.updatedAt,
    conversationCount: value.conversationCount ?? null, lastActivityAt: value.lastActivityAt ?? null,
    position: value.position ?? null,
  }
}

export const decodeProjects = (value: unknown): CodingProject[] =>
  list(value, decodeProject, 'The project list', project => project.id)

export type ImportReport = {
  files: number
  directories: number
  symbolicLinks: number
  bytes: number
  skippedSpecial: number
  skippedRuntime: number
  skippedRepositories: number
}

/** `conversation`: the chat that moved into the project, or null; its worktree is created again before its next turn after a `worktreeError`. */
export type ProjectCreated = { project: CodingProject; import: ImportReport | null; omittedFiles: string[]
  conversation: CodingConversation | null; worktreeError: string | null }

export function decodeProjectCreated(value: unknown): ProjectCreated {
  const label = 'Project creation'
  if (!isRecord(value) || !isStrings(value.omittedFiles, 50)) invalid(label)
  let report: ImportReport | null = null
  if (value.import !== null) {
    const raw = value.import
    if (!isRecord(raw)) invalid(label)
    const fields = ['files', 'directories', 'symbolicLinks', 'bytes', 'skippedSpecial', 'skippedRuntime', 'skippedRepositories'] as const
    if (!fields.every(field => isCount(raw[field]))) invalid(label)
    report = Object.fromEntries(fields.map(field => [field, raw[field]])) as ImportReport
  }
  const project = decodeProject(value.project)
  const moved = isRecord(value.conversation) ? decodeCodingConversationCreated(value, project.id) : null
  return { project, import: report, omittedFiles: value.omittedFiles, conversation: moved?.conversation ?? null, worktreeError: moved?.worktreeError ?? null }
}

/** A file or folder of an agent's workspace, and what the conversation has to do with it (ProjectFromConversation.Source). */
export type ProjectSource = {
  path: string
  kind: 'directory' | 'file'
  /** Files under it the conversation, or a subagent of it, changed with its file tools. */
  changedFiles: number
  /** The conversation's commands or file reads name it. */
  mentioned: boolean
  /** Other conversations of the agent that changed files under it. */
  otherConversations: number
  suggested: boolean
}

export type ProjectSources = { conversationId: string; agentId: string; title: string
  /** Why the conversation cannot move now, or null. */
  refusal: string | null
  entries: ProjectSource[]; truncated: boolean }

export function decodeProjectSources(value: unknown, conversationId: string): ProjectSources {
  const label = 'Workspace files'
  if (!isRecord(value) || value.conversationId !== conversationId || !isId(value.agentId) || typeof value.title !== 'string'
      || !optionalText(value.refusal, 1000) || typeof value.truncated !== 'boolean' || !Array.isArray(value.entries)) invalid(label)
  const entries = value.entries.map((entry): ProjectSource => {
    if (!isRecord(entry) || typeof entry.path !== 'string' || entry.path === '' || !isOneOf(['directory', 'file'] as const, entry.kind)
        || !isCount(entry.changedFiles) || typeof entry.mentioned !== 'boolean' || !isCount(entry.otherConversations)
        || typeof entry.suggested !== 'boolean') invalid(label)
    return { path: entry.path, kind: entry.kind, changedFiles: entry.changedFiles, mentioned: entry.mentioned,
      otherConversations: entry.otherConversations, suggested: entry.suggested }
  })
  if (new Set(entries.map(entry => entry.path)).size !== entries.length) invalid(label)
  return { conversationId, agentId: value.agentId, title: value.title, refusal: value.refusal, entries, truncated: value.truncated }
}

/** A path typed for a file or folder of an agent's workspace, as the server stores it; '' for the workspace itself. */
export function workspaceFilePath(typed: string): string {
  const path = typed.trim().replaceAll('\\', '/').replace(/^(?:\.?\/)+|\/+$/g, '')
  if (path.length > MAX_IMPORT_PATH_LENGTH || path.split('/').some(segment => segment === '..'))
    throw new Error('The path must be relative and inside the agent workspace, without “..”.')
  return path === '.' ? '' : path
}

export type ProjectDraft = {
  name: string
  source: 'empty' | 'import' | 'conversation' | 'clone'
  importAgentId: string
  importPath: string
  /** The chat that moves into the project, and the files and folders of its agent's workspace that are copied with it. */
  conversationAgentId: string
  conversationId: string
  conversationPaths: string[]
  /** The one chosen folder that becomes the project's root, or null: the files keep their paths. */
  conversationRoot: string | null
  cloneUrl: string
  /** Write-only: sent once with the clone request, never shown again. */
  cloneToken: string
  defaultBranch: string
  defaultAgentId: string
  /** Append the installed language packs' ignore patterns to the new repository's .gitignore. */
  addDefaultIgnores: boolean
  /** Where the project lives; a remote share needs no other change to the request. */
  storage: StorageDraft
}

export const emptyProjectDraft = (agentId: string): ProjectDraft => ({
  name: '', source: 'empty', importAgentId: agentId, importPath: '', conversationAgentId: agentId, conversationId: '', conversationPaths: [],
  conversationRoot: null, cloneUrl: '', cloneToken: '', defaultBranch: 'main',
  defaultAgentId: agentId, addDefaultIgnores: false, storage: emptyStorageDraft(),
})

/** POST /api/projects. Field errors name the field the server would reject (storage ones throw
 * StorageDraftError with the input). A clone takes the repository's default branch, so the body names none. */
export function projectCreateBody(draft: ProjectDraft) {
  const name = draft.name.trim()
  if (name.length === 0 || name.length > MAX_PROJECT_NAME_LENGTH)
    throw new Error(`Enter a project name of 1 to ${MAX_PROJECT_NAME_LENGTH} characters.`)
  const defaultBranch = draft.defaultBranch.trim() || 'main'
  if (draft.source !== 'clone' && !isDefaultBranchName(defaultBranch)) throw new Error(defaultBranchError)
  if (draft.defaultAgentId !== '' && !isId(draft.defaultAgentId)) throw new Error('Choose a listed default agent.')
  const body: { name: string; defaultBranch?: string; defaultAgentId: string | null
    import?: { agentId: string; path: string } | { conversationId: string; path: string } | { conversationId: string; paths: string[] };
    clone?: { url: string; token?: string }; addDefaultIgnores?: true; storage?: ReturnType<typeof storageRequestBody> }
    = { name, defaultAgentId: draft.defaultAgentId === '' ? null : draft.defaultAgentId }
  const storage = storageRequestBody(draft.storage)
  if (storage) body.storage = storage
  if (draft.source === 'clone') {
    const url = draft.cloneUrl.trim()
    if (!githubUrl.test(url)) throw new Error('Enter the repository as https://github.com/OWNER/REPOSITORY.')
    const token = draft.cloneToken.trim()
    if (/\s/.test(token)) throw new Error('A token contains no spaces or line breaks.')
    body.clone = token === '' ? { url } : { url, token }
    return body
  }
  body.defaultBranch = defaultBranch
  if (draft.addDefaultIgnores) body.addDefaultIgnores = true
  if (draft.source === 'import') {
    if (!isId(draft.importAgentId)) throw new Error('Choose the agent whose workspace is copied.')
    const path = draft.importPath.trim().replaceAll('\\', '/').replace(/^\/+|\/+$/g, '')
    if (path.length > MAX_IMPORT_PATH_LENGTH || path.split('/').some(segment => segment === '..'))
      throw new Error('The folder must be a relative path inside the agent workspace, without “..”.')
    body.import = { agentId: draft.importAgentId, path: path === '' ? '.' : path }
  }
  if (draft.source === 'conversation') {
    if (!isId(draft.conversationId)) throw new Error('Choose the conversation that moves into the project.')
    body.import = draft.conversationRoot !== null
      ? { conversationId: draft.conversationId, path: draft.conversationRoot }
      : { conversationId: draft.conversationId, paths: draft.conversationPaths }
  }
  return body
}

export type ProjectSettingsDraft = {
  name: string
  defaultAgentId: string
  defaultProviderId: string
  defaultModel: string
  softQuotaGiB: string
  /** Sorted pack ids, or null for every installed pack. */
  languagePacks: string[] | null
  formatOnEdit: 'file' | 'on' | 'off'
}

export const projectSettingsDraft = (project: CodingProject): ProjectSettingsDraft => ({
  name: project.name, defaultAgentId: project.defaultAgentId ?? '', defaultProviderId: project.defaultProviderId ?? '',
  defaultModel: project.defaultModel ?? '', softQuotaGiB: formatGiB(project.softQuotaBytes),
  languagePacks: project.language.packs === null ? null : [...project.language.packs].sort(),
  formatOnEdit: project.language.formatOnEdit === null ? 'file' : project.language.formatOnEdit ? 'on' : 'off',
})

const GIB = 1024 ** 3
const formatGiB = (bytes: number) => String(Math.round(bytes / GIB * 100) / 100)

/**
 * PUT /api/projects/{id}: a full replacement of the editable settings at the project's revision.
 * The quota field shows GiB to two decimals, so a quota the user did not edit is sent back as the
 * saved bytes rather than as the rounded text (which could change it, or round it below the minimum).
 */
export function projectUpdateBody(draft: ProjectSettingsDraft, saved: Pick<CodingProject, 'revision' | 'softQuotaBytes'>) {
  const revision = saved.revision
  const name = draft.name.trim()
  if (name.length === 0 || name.length > MAX_PROJECT_NAME_LENGTH)
    throw new Error(`Enter a project name of 1 to ${MAX_PROJECT_NAME_LENGTH} characters.`)
  if (draft.defaultAgentId !== '' && !isId(draft.defaultAgentId)) throw new Error('Choose a listed default agent.')
  if (draft.defaultProviderId !== '' && !isId(draft.defaultProviderId)) throw new Error('Choose a listed provider.')
  const model = draft.defaultModel.trim()
  if (model !== '' && draft.defaultProviderId === '') throw new Error('A default model needs its provider.')
  const gib = Number(draft.softQuotaGiB)
  const quota = draft.softQuotaGiB === formatGiB(saved.softQuotaBytes) ? saved.softQuotaBytes : Math.round(gib * GIB)
  if (draft.softQuotaGiB.trim() === '' || !Number.isFinite(gib) || quota < MIN_SOFT_QUOTA_BYTES || quota > MAX_SOFT_QUOTA_BYTES)
    throw new Error('The soft quota must be from 0.001 GiB to 1,048,576 GiB.')
  if (draft.languagePacks !== null && draft.languagePacks.length > MAX_PROJECT_LANGUAGE_PACKS)
    throw new Error(`Select at most ${MAX_PROJECT_LANGUAGE_PACKS} language packs.`)
  return {
    revision, name, defaultAgentId: draft.defaultAgentId || null, defaultProviderId: draft.defaultProviderId || null,
    defaultModel: model === '' ? null : model, softQuotaBytes: quota,
    language: { packs: draft.languagePacks, formatOnEdit: draft.formatOnEdit === 'file' ? null : draft.formatOnEdit === 'on' },
  }
}

/** PUT /api/projects/{id}/default-branch: renames a local-only project's default branch at `revision`. */
export function defaultBranchBody(name: string, revision: number) {
  const trimmed = name.trim()
  if (!isDefaultBranchName(trimmed)) throw new Error(defaultBranchError)
  return { revision, name: trimmed }
}

// Coding conversations -----------------------------------------------------------------------

/** `merged` is written by the upstream integration when a pull request merges (docs/upstream.md).
 * `parked`: an isolated subagent's branch kept after it retired with unmerged work (docs/coding.md). */
export const branchStatuses = ['active', 'merged', 'abandoned', 'parked'] as const
export type BranchStatus = typeof branchStatuses[number]
export type CodingMode = 'plan' | 'build'
export type WorktreeState = 'pending' | 'present' | 'removed'

export type CodingConversation = {
  conversationId: string
  projectId: string
  agentId: string
  title: string | null
  branchName: string
  baseCommit: string
  forkedFromCheckpointId: string | null
  status: BranchStatus
  worktree: { state: WorktreeState; error: string | null }
  mode: CodingMode
  modeRevision: number
  syncOperation: 'rebase' | 'merge' | 'squash' | null
  lastActivityAt: string
  createdAt: string
}

const worktreeStates = ['pending', 'present', 'removed'] as const
/**
 * The server's transient maintenance states (docs/coding.md "Maintenance and storage") as the views treat them: a
 * worktree being cleaned (`reclaiming`) is still there, and one being removed (`removing`) is already refused as
 * removed by every read. A failed removal goes back to `present` in a later snapshot.
 */
const transientWorktreeStates: Record<string, WorktreeState> = { reclaiming: 'present', removing: 'removed' }
const worktreeState = (value: unknown): WorktreeState | null =>
  isOneOf(worktreeStates, value) ? value : typeof value === 'string' && Object.hasOwn(transientWorktreeStates, value) ? transientWorktreeStates[value]! : null
const modes = ['plan', 'build'] as const
/** `squash`: a merge from an isolated subagent's branch (git_sync start source). */
const syncOperations = ['rebase', 'merge', 'squash'] as const

function decodeCodingConversation(value: unknown, projectId?: string): CodingConversation {
  const label = 'The coding conversation'
  if (!isRecord(value) || !isId(value.conversationId) || !isId(value.projectId)
    || (projectId !== undefined && value.projectId !== projectId) || !isId(value.agentId)
    || !optionalText(value.title, MAX_CODING_TITLE_LENGTH) || typeof value.branchName !== 'string'
    || !branchPattern.test(value.branchName) || !isSha(value.baseCommit) || !optionalId(value.forkedFromCheckpointId)
    || !isOneOf(branchStatuses, value.status) || !isRecord(value.worktree) || worktreeState(value.worktree.state) === null
    || !optionalText(value.worktree.error, 1000) || !isOneOf(modes, value.mode)
    || !Number.isSafeInteger(value.modeRevision) || (value.modeRevision as number) < 1
    || !(value.syncOperation === null || isOneOf(syncOperations, value.syncOperation))
    || !isTimestamp(value.lastActivityAt) || !isTimestamp(value.createdAt)) invalid(label)
  return {
    conversationId: value.conversationId, projectId: value.projectId, agentId: value.agentId, title: value.title,
    branchName: value.branchName, baseCommit: value.baseCommit, forkedFromCheckpointId: value.forkedFromCheckpointId,
    status: value.status, worktree: { state: worktreeState(value.worktree.state)!, error: value.worktree.error as string | null },
    mode: value.mode, modeRevision: value.modeRevision as number, syncOperation: value.syncOperation,
    lastActivityAt: value.lastActivityAt, createdAt: value.createdAt,
  }
}

const pullRequestStates = ['open', 'closed', 'merged'] as const

/** A pull request as the rail lists it. */
export type PullRequestSummary = { number: number; state: typeof pullRequestStates[number]; url: string }

/** A row of GET /api/projects/{id}/conversations: the conversation with its branch details. */
export type CodingConversationRow = CodingConversation & {
  /** Against the default branch; null while the branch does not exist (pending, archived) or git is unavailable. */
  ahead: number | null
  behind: number | null
  pullRequest: PullRequestSummary | null
  /** A turn of the conversation is queued or running. */
  running: boolean
  /** A question of the agent (`ask_user`) waits for the user's answer: the conversation list's "Needs input". */
  needsInput: boolean
  /** Its place in the project's list while that has the person's own order (listOrder.ts). */
  position: number | null
}

const pullRequestUrl = /^https:\/\/github\.com\/[^/\s]+\/[^/\s]+\/pull\/\d+$/

function decodeCodingConversationRow(value: unknown, projectId: string): CodingConversationRow {
  const label = 'The conversation list'
  const conversation = decodeCodingConversation(value, projectId)
  if (!isRecord(value) || (value.ahead === null) !== (value.behind === null)
    || !(value.ahead === null || isCount(value.ahead)) || !(value.behind === null || isCount(value.behind))
    || typeof value.running !== 'boolean' || typeof value.needsInput !== 'boolean' || !optionalPlace(value.position)) invalid(label)
  let pullRequest: PullRequestSummary | null = null
  if (value.pullRequest !== null) {
    const raw = value.pullRequest
    if (!isRecord(raw) || !Number.isSafeInteger(raw.number) || (raw.number as number) < 1
      || !isOneOf(pullRequestStates, raw.state) || typeof raw.url !== 'string' || !pullRequestUrl.test(raw.url))
      invalid(label)
    pullRequest = { number: raw.number as number, state: raw.state, url: raw.url }
  }
  return { ...conversation, ahead: value.ahead as number | null, behind: value.behind as number | null, pullRequest,
    running: value.running, needsInput: value.needsInput, position: value.position ?? null }
}

export const decodeCodingConversations = (value: unknown, projectId: string): CodingConversationRow[] =>
  list(value, item => decodeCodingConversationRow(item, projectId), 'The conversation list', item => item.conversationId)

export type CodingConversationCreated = { conversation: CodingConversation; worktreeError: string | null }

export function decodeCodingConversationCreated(value: unknown, projectId: string): CodingConversationCreated {
  if (!isRecord(value) || !optionalText(value.worktreeError, 4000)) invalid('Conversation creation')
  return { conversation: decodeCodingConversation(value.conversation, projectId), worktreeError: value.worktreeError }
}

export type CodingConversationDraft = { title: string; agentId: string; forkFromCheckpointId: string | null
  /** Its own number of subagents (subagentNumber.ts). Null takes the agent's, or for a fork the number of the original. */
  subagentNumber: number | null }

/** POST /api/projects/{id}/conversations. A blank title takes the server's default. */
export function codingConversationBody(draft: CodingConversationDraft) {
  const title = draft.title.trim()
  if (title.length > MAX_CODING_TITLE_LENGTH) throw new Error(`Titles are limited to ${MAX_CODING_TITLE_LENGTH} characters.`)
  if (!isId(draft.agentId)) throw new Error('Choose the agent for this conversation.')
  if (draft.forkFromCheckpointId !== null && !isId(draft.forkFromCheckpointId)) throw new Error('The fork checkpoint is invalid.')
  return { title: title === '' ? null : title, agentId: draft.agentId, forkFromCheckpointId: draft.forkFromCheckpointId, subagentNumber: draft.subagentNumber }
}

// Checkpoints, diagnostics and the live coding state ----------------------------------------

const checkpointKinds = ['base', 'snapshot', 'turn', 'milestone', 'sync'] as const
export type CheckpointKind = typeof checkpointKinds[number]

export type CodingCheckpoint = {
  id: string
  sequence: number
  kind: CheckpointKind
  runId: string | null
  runSequence: number | null
  label: string | null
  commit: string
  filesChanged: number
  insertions: number
  deletions: number
  omittedFiles: string[]
  available: boolean
  /** Where this branched conversation started; the checkpoints before it came with the history. */
  branchStart: boolean
  createdAt: string
}

function decodeCheckpoint(value: unknown): CodingCheckpoint {
  if (!isRecord(value) || !isId(value.id) || !Number.isSafeInteger(value.sequence) || (value.sequence as number) < 1
    || !isOneOf(checkpointKinds, value.kind) || !optionalId(value.runId)
    || !(value.runSequence === null || isCount(value.runSequence)) || !optionalText(value.label, 200)
    || !isSha(value.commit) || !isCount(value.filesChanged) || !isCount(value.insertions) || !isCount(value.deletions)
    || !isStrings(value.omittedFiles, 1000) || typeof value.available !== 'boolean' || !isTimestamp(value.createdAt))
    invalid('The checkpoint')
  return {
    id: value.id, sequence: value.sequence as number, kind: value.kind, runId: value.runId,
    runSequence: value.runSequence as number | null, label: value.label, commit: value.commit,
    filesChanged: value.filesChanged, insertions: value.insertions, deletions: value.deletions,
    omittedFiles: value.omittedFiles, available: value.available, branchStart: value.branchStart === true, createdAt: value.createdAt,
  }
}

export type CheckpointPage = { checkpoints: CodingCheckpoint[]; more: boolean }

/** A milestone's name as the server takes it: one line of 1 to this many characters after trimming. */
export const MAX_CHECKPOINT_LABEL_LENGTH = 200

/**
 * POST .../checkpoints (the user's milestone): the recorded checkpoint, which has no run, or the server's note when
 * nothing was uncommitted (nothing is recorded then).
 */
export type MilestoneSaved = { status: 'saved'; checkpoint: CodingCheckpoint } | { status: 'no_changes'; note: string }

export function decodeMilestoneSaved(value: unknown): MilestoneSaved {
  if (isRecord(value) && value.status === 'no_changes' && value.checkpoint === null && isText(value.note, 500))
    return { status: 'no_changes', note: value.note }
  if (!isRecord(value) || value.status !== 'saved') invalid('The saved milestone')
  const checkpoint = decodeCheckpoint(value.checkpoint)
  if (checkpoint.kind !== 'milestone' || checkpoint.runId !== null || checkpoint.label === null) invalid('The saved milestone')
  return { status: 'saved', checkpoint }
}

export function decodeCheckpointPage(value: unknown): CheckpointPage {
  if (!isRecord(value) || typeof value.more !== 'boolean') invalid('The checkpoint list')
  const checkpoints = list(value.checkpoints, decodeCheckpoint, 'The checkpoint list', item => item.id)
  // Newest first, by strictly decreasing sequence.
  if (checkpoints.some((item, index) => index > 0 && item.sequence >= checkpoints[index - 1]!.sequence))
    invalid('The checkpoint list')
  return { checkpoints, more: value.more }
}

const diagnosticKinds = ['snapshot_failed', 'turn_commit_failed', 'invariant_violation', 'worktree_unavailable',
  'large_files_omitted', 'maintenance_failed', 'storage_warning'] as const
export type DiagnosticKind = typeof diagnosticKinds[number]

export type CodingDiagnostic = {
  id: string
  projectId: string
  conversationId: string | null
  runId: string | null
  kind: DiagnosticKind
  code: string
  message: string
  occurrences: number
  createdAt: string
  lastSeenAt: string
}

export function decodeDiagnostic(value: unknown): CodingDiagnostic {
  if (!isRecord(value) || !isId(value.id) || !isId(value.projectId) || !optionalId(value.conversationId)
    || !optionalId(value.runId) || !isOneOf(diagnosticKinds, value.kind) || typeof value.code !== 'string'
    || !codePattern.test(value.code) || !isText(value.message, 1000) || !Number.isSafeInteger(value.occurrences)
    || (value.occurrences as number) < 1 || !isTimestamp(value.createdAt) || !isTimestamp(value.lastSeenAt))
    invalid('The coding diagnostic')
  return {
    id: value.id, projectId: value.projectId, conversationId: value.conversationId, runId: value.runId, kind: value.kind,
    code: value.code, message: value.message, occurrences: value.occurrences as number, createdAt: value.createdAt,
    lastSeenAt: value.lastSeenAt,
  }
}

export type RewindScope = 'files' | 'files_and_conversation'

/** The redoable user rewind: shown (with Redo) until the next message is admitted or it is redone. */
export type PendingRewindView = {
  rewindId: string
  scope: RewindScope
  checkpointId: string
  sequence: number
  restoredFileCount: number
  createdAt: string
  /** False once the user's own sync or milestone moved the branch on: the rewind still applies at the next message. */
  redoable: boolean
}

function decodePendingRewind(value: unknown, label: string): PendingRewindView | null {
  if (value === null) return null
  if (!isRecord(value) || !isId(value.rewindId) || !isOneOf(['files', 'files_and_conversation'] as const, value.scope)
    || !isId(value.checkpointId) || !Number.isSafeInteger(value.sequence) || (value.sequence as number) < 1
    || !isCount(value.restoredFileCount) || !isTimestamp(value.createdAt) || typeof value.redoable !== 'boolean') invalid(label)
  return { rewindId: value.rewindId, scope: value.scope, checkpointId: value.checkpointId, sequence: value.sequence as number,
    restoredFileCount: value.restoredFileCount, createdAt: value.createdAt, redoable: value.redoable }
}

/** The Plan-mode question asking to switch to Build (`ask_user` intent `request_build_mode`), by tool execution ID. */
export type BuildRequest = { questionId: string }

function decodeBuildRequest(value: unknown, label: string): BuildRequest | null {
  if (value === null) return null
  if (!isRecord(value) || !isId(value.questionId)) invalid(label)
  return { questionId: value.questionId }
}

/** The bounded, database-only `coding` section of a conversation-state snapshot. */
export type CodingSnapshot = {
  projectId: string
  projectName: string
  branch: string
  base: string
  /** The recorded default-branch commit; it changes when upstream main fast-forwards. */
  mainCommit: string | null
  mode: CodingMode
  modeRevision: number
  worktreeState: WorktreeState
  /** Why the worktree could not be made (it is tried again before the next turn), or null. */
  worktreeError: string | null
  syncOperation: 'rebase' | 'merge' | 'squash' | null
  checkpointCount: number
  latestCheckpoint: CodingCheckpoint | null
  pendingRewind: PendingRewindView | null
  buildRequested: BuildRequest | null
  diagnostics: CodingDiagnostic[]
  /** Open (or cleanup-unconfirmed) project terminals; live state comes from the terminal API. */
  terminals: CodingTerminalEntry[]
  /** The recorded project-diagnostics analysis (it grows with each one recorded); null before the first. */
  projectDiagnosticsRevision: number | null
  /** How many isolated subagents' branches are parked here (their list is in GET .../coding). */
  parkedBranches: number
}

export function decodeCodingSnapshot(value: unknown): CodingSnapshot {
  const label = 'The coding state'
  if (!isRecord(value) || !isId(value.projectId) || !isText(value.projectName, MAX_PROJECT_NAME_LENGTH)
    || typeof value.branch !== 'string' || !branchPattern.test(value.branch) || typeof value.base !== 'string'
    // The default branch, or for an isolated subagent's conversation its parent's branch (as GET .../coding's base).
    || !(DEFAULT_BRANCH_PATTERN.test(value.base) || branchPattern.test(value.base)) || !optionalSha(value.mainCommit)
    || !isOneOf(modes, value.mode) || !Number.isSafeInteger(value.modeRevision)
    || (value.modeRevision as number) < 1 || worktreeState(value.worktreeState) === null
    || !(value.worktreeError === undefined || optionalText(value.worktreeError, 4000))
    || !(value.syncOperation === null || isOneOf(syncOperations, value.syncOperation)) || !isCount(value.checkpointCount)
    || !Array.isArray(value.diagnostics) || value.diagnostics.length > 10
    || !Array.isArray(value.terminals) || value.terminals.length > MAX_CODING_TERMINALS
    || !(value.projectDiagnosticsRevision === null || isRevision(value.projectDiagnosticsRevision))
    || !(value.parkedBranches === undefined || isCount(value.parkedBranches)))
    invalid(label)
  const latestCheckpoint = value.latestCheckpoint === null ? null : decodeCheckpoint(value.latestCheckpoint)
  if ((latestCheckpoint === null) !== (value.checkpointCount === 0)) invalid(label)
  return {
    projectId: value.projectId, projectName: value.projectName, branch: value.branch, base: value.base,
    mainCommit: value.mainCommit as string | null, mode: value.mode,
    modeRevision: value.modeRevision as number, worktreeState: worktreeState(value.worktreeState)!,
    worktreeError: (value.worktreeError as string | null | undefined) ?? null, syncOperation: value.syncOperation,
    checkpointCount: value.checkpointCount, latestCheckpoint, pendingRewind: decodePendingRewind(value.pendingRewind, label),
    buildRequested: decodeBuildRequest(value.buildRequested, label),
    diagnostics: list(value.diagnostics, decodeDiagnostic, label, item => item.id),
    terminals: list(value.terminals, decodeTerminalEntry, label, item => item.id),
    projectDiagnosticsRevision: value.projectDiagnosticsRevision as number | null,
    parkedBranches: (value.parkedBranches as number | undefined) ?? 0,
  }
}

/** Snapshot validation (appState.isConversationState): a malformed section rejects the frame. */
export function isCodingSnapshot(value: unknown): boolean {
  try { decodeCodingSnapshot(value); return true } catch { return false }
}

export type InvariantViolation = { code: string; message: string }

export type CodingGitState = {
  head: string | null
  ahead: number
  behind: number
  changed: { status: string; path: string }[]
  changedTruncated: boolean
  conflicts: string[]
  invariantViolations: InvariantViolation[]
}

/** GET /api/conversations/{id}/coding: the live git view, including the invariant guard. */
export type CodingState = {
  conversation: CodingConversation
  base: string
  planPath: string
  /** The plan file of the conversation this one was branched from, until this one writes its own. */
  earlierPlanPath: string | null
  git: CodingGitState | null
  gitError: string | null
  latestCheckpoint: CodingCheckpoint | null
  pendingRewind: PendingRewindView | null
  buildRequested: BuildRequest | null
  diagnostics: CodingDiagnostic[]
  /** Isolated subagents of this conversation that retired with unmerged work: their branches, kept for the user. */
  parkedBranches: ParkedBranch[]
}

/** Work on a subagent branch that its parent's branch does not contain (SubagentWorktrees.Unmerged). */
export type UnmergedWork = { commits: number; files: number; insertions: number; deletions: number }

export type ParkedBranch = {
  /** The retired subagent's conversation (its transcript). */
  conversationId: string
  handle: string
  title: string | null
  branch: string
  parkedAt: string
  unmerged: UnmergedWork | null
}

function decodeUnmergedWork(value: unknown, label: string): UnmergedWork | null {
  if (value === null || value === undefined) return null
  if (!isRecord(value) || !isCount(value.commits) || !isCount(value.files) || !isCount(value.insertions) || !isCount(value.deletions))
    invalid(label)
  return { commits: value.commits, files: value.files, insertions: value.insertions, deletions: value.deletions }
}

const handlePattern = /^[a-z][a-z0-9-]{0,22}[0-9]$/

function decodeParkedBranch(value: unknown): ParkedBranch {
  const label = 'A parked branch'
  if (!isRecord(value) || !isId(value.conversationId) || typeof value.handle !== 'string' || !handlePattern.test(value.handle)
    || !optionalText(value.title, 200) || typeof value.branch !== 'string' || !branchPattern.test(value.branch)
    || !isTimestamp(value.parkedAt)) invalid(label)
  return { conversationId: value.conversationId, handle: value.handle, title: value.title, branch: value.branch, parkedAt: value.parkedAt,
    unmerged: decodeUnmergedWork(value.unmerged, label) }
}

const earlierPlanPattern = /^\.harness\/plans\/[0-9a-f-]{36}\.md$/

export function decodeCodingState(value: unknown, conversationId: string): CodingState {
  const label = 'The coding state'
  // An isolated subagent's base is its parent's branch.
  if (!isRecord(value) || typeof value.base !== 'string' || !(DEFAULT_BRANCH_PATTERN.test(value.base) || branchPattern.test(value.base))
    || typeof value.planPath !== 'string' || value.planPath !== `.harness/plans/${conversationId.toLowerCase()}.md`
    || !(value.earlierPlanPath === undefined || value.earlierPlanPath === null
      || typeof value.earlierPlanPath === 'string' && earlierPlanPattern.test(value.earlierPlanPath))
    || !optionalText(value.gitError, 4000)) invalid(label)
  const conversation = decodeCodingConversation(value.conversation)
  if (conversation.conversationId.toLowerCase() !== conversationId.toLowerCase()) invalid(label)
  let git: CodingGitState | null = null
  if (value.git !== null) {
    const raw = value.git
    if (!isRecord(raw) || !optionalText(raw.head, 255) || !isCount(raw.ahead) || !isCount(raw.behind)
      || !Array.isArray(raw.changed) || raw.changed.length > 50 || typeof raw.changedTruncated !== 'boolean'
      || !isStrings(raw.conflicts, 100_000) || !Array.isArray(raw.invariantViolations)) invalid(label)
    git = {
      head: raw.head, ahead: raw.ahead, behind: raw.behind, changedTruncated: raw.changedTruncated, conflicts: raw.conflicts,
      changed: raw.changed.map(entry => {
        if (!isRecord(entry) || typeof entry.status !== 'string' || entry.status.length !== 2 || !isText(entry.path, 4096))
          invalid(label)
        return { status: entry.status, path: entry.path }
      }),
      invariantViolations: raw.invariantViolations.map(entry => {
        if (!isRecord(entry) || typeof entry.code !== 'string' || !codePattern.test(entry.code) || !isText(entry.message, 4000))
          invalid(label)
        return { code: entry.code, message: entry.message }
      }),
    }
  }
  return {
    conversation, base: value.base, planPath: value.planPath, git, gitError: value.gitError,
    earlierPlanPath: value.earlierPlanPath ?? null,
    latestCheckpoint: value.latestCheckpoint === null ? null : decodeCheckpoint(value.latestCheckpoint),
    pendingRewind: decodePendingRewind(value.pendingRewind, label), buildRequested: decodeBuildRequest(value.buildRequested, label),
    diagnostics: list(value.diagnostics, decodeDiagnostic, label, item => item.id),
    parkedBranches: value.parkedBranches === undefined ? [] : list(value.parkedBranches, decodeParkedBranch, label, item => item.conversationId),
  }
}

/** GET .../parked-branches/{id}/diff: the parked branch's work since its last merge here. */
export type ParkedDiff = { branch: string; fromCommit: string; filesChanged: number; insertions: number; deletions: number; patch: string;
  truncated: boolean }

export function decodeParkedDiff(value: unknown): ParkedDiff {
  if (!isRecord(value) || typeof value.branch !== 'string' || !branchPattern.test(value.branch) || !isSha(value.fromCommit)
    || !isCount(value.filesChanged) || !isCount(value.insertions) || !isCount(value.deletions) || typeof value.patch !== 'string'
    || typeof value.truncated !== 'boolean') invalid('The parked branch diff')
  return { branch: value.branch, fromCommit: value.fromCommit, filesChanged: value.filesChanged, insertions: value.insertions,
    deletions: value.deletions, patch: value.patch, truncated: value.truncated }
}

/** POST .../parked-branches/{id}/merge: merged (one commit on this conversation's branch) or nothing left to merge. */
export type ParkedMerge = { status: 'merged' | 'up_to_date'; commit: string | null; filesChanged: number; insertions: number; deletions: number }

export function decodeParkedMerge(value: unknown): ParkedMerge {
  if (!isRecord(value) || !(value.status === 'merged' || value.status === 'up_to_date') || !optionalSha(value.commit)
    || !isCount(value.filesChanged) || !isCount(value.insertions) || !isCount(value.deletions)) invalid('The merge result')
  return { status: value.status, commit: value.commit as string | null, filesChanged: value.filesChanged, insertions: value.insertions,
    deletions: value.deletions }
}

/**
 * POST .../coding/sync (the user's "Sync with <base>"): the branch's commits were rebased onto the base branch, or it
 * already contained it; `ahead` and `behind` are the branch's counts afterwards.
 */
export type SyncResult = { status: 'synced' | 'up_to_date'; ahead: number; behind: number }

export function decodeSyncResult(value: unknown): SyncResult {
  if (!isRecord(value) || !(value.status === 'synced' || value.status === 'up_to_date') || !isCount(value.ahead) || !isCount(value.behind))
    invalid('The sync result')
  return { status: value.status, ahead: value.ahead, behind: value.behind }
}

/**
 * The conflicted paths of that route's `409 sync_conflicts` (the rebase was undone: branch and files are as before),
 * or null for any other failure. At most 200 paths are sent.
 */
export function syncConflicts(failure: unknown): string[] | null {
  if (!(failure instanceof ApiError) || failure.status !== 409 || failure.code !== 'sync_conflicts') return null
  const details = failure.details
  return isRecord(details) && isStrings(details.conflicts, 200) ? details.conflicts : []
}

export type ModeResult = { mode: CodingMode; revision: number }

export function decodeModeResult(value: unknown): ModeResult {
  if (!isRecord(value) || !isOneOf(modes, value.mode) || !Number.isSafeInteger(value.revision) || (value.revision as number) < 1)
    invalid('The mode change')
  return { mode: value.mode, revision: value.revision as number }
}

/**
 * A 409 from PUT .../coding/mode that names running background commands and open Build-mode
 * terminals (CodingRunningJobsException); `cancelRunning` cancels and closes them.
 */
export function runningJobsRefusal(details: unknown): { jobs: string[]; terminals: string[] } | null {
  if (!isRecord(details)) return null
  const identities = (value: unknown, limit: number): value is string[] => Array.isArray(value) && value.length <= limit
    && value.every(id => isId(id) && id !== '00000000-0000-0000-0000-000000000000')
    && new Set(value.map(id => id.toLowerCase())).size === value.length
  // The installation may have admitted these jobs under an earlier, higher owner limit.
  if (!identities(details.runningJobs, 4096)) return null
  const terminals = details.openTerminals === undefined ? [] : details.openTerminals
  if (!identities(terminals, MAX_CODING_TERMINALS) || details.runningJobs.length + terminals.length === 0) return null
  return { jobs: details.runningJobs, terminals }
}

// Diffs and rewinds ---------------------------------------------------------------------------

export type CodingDiff = {
  from: string
  filesChanged: number
  insertions: number
  deletions: number
  diff: string
  truncated: boolean
  omittedFiles: string[]
}

export function decodeCodingDiff(value: unknown): CodingDiff {
  if (!isRecord(value) || !isSha(value.from) || !isCount(value.filesChanged) || !isCount(value.insertions)
    || !isCount(value.deletions) || typeof value.diff !== 'string' || typeof value.truncated !== 'boolean'
    || !isStrings(value.omittedFiles, 50)) invalid('The diff')
  return {
    from: value.from, filesChanged: value.filesChanged, insertions: value.insertions, deletions: value.deletions,
    diff: value.diff, truncated: value.truncated, omittedFiles: value.omittedFiles,
  }
}

/**
 * What a checkpoint diff compares against: `parent` (a turn commit or milestone against the branch
 * tip before it, so the whole turn, matching its stats), `previous` (a step or sync against the
 * checkpoint before it), `checkpoint` (an explicitly chosen one) or `none` (the branch start).
 */
export type CheckpointDiffBase = 'parent' | 'previous' | 'checkpoint' | 'none'

export type CheckpointDiff = {
  checkpoint: CodingCheckpoint
  base: CheckpointDiffBase
  from: string | null
  fromCommit: string | null
  diff: string
  truncated: boolean
}

export function decodeCheckpointDiff(value: unknown, checkpointId: string): CheckpointDiff {
  const label = 'The checkpoint diff'
  if (!isRecord(value) || !isOneOf(['parent', 'previous', 'checkpoint', 'none'] as const, value.base) || !optionalId(value.from)
    || !optionalSha(value.fromCommit) || typeof value.diff !== 'string' || typeof value.truncated !== 'boolean'
    || (value.from === null) !== (value.base === 'parent' || value.base === 'none')
    || (value.fromCommit === null) !== (value.base === 'none')) invalid(label)
  const checkpoint = decodeCheckpoint(value.checkpoint)
  if (checkpoint.id !== checkpointId) invalid(label)
  return { checkpoint, base: value.base, from: value.from, fromCommit: value.fromCommit as string | null, diff: value.diff,
    truncated: value.truncated }
}

export type RewindOutcome = {
  rewindId: string
  scope: RewindScope
  state: string
  checkpoint: CodingCheckpoint
  /** How many paths were restored (CodingRestoreOutcome.RestoredPaths): a count, not the paths. */
  restoredFiles: number
  branchResetTo: string | null
  conversationHiddenAtNextMessage: boolean
}

export function decodeRewindOutcome(value: unknown, checkpointId: string, scope: RewindScope): RewindOutcome {
  const label = 'The rewind'
  if (!isRecord(value) || !isId(value.rewindId) || value.scope !== scope || !isText(value.state, 40)
    || !isCount(value.restoredFiles) || !optionalSha(value.branchResetTo)
    || value.conversationHiddenAtNextMessage !== (scope === 'files_and_conversation')) invalid(label)
  const checkpoint = decodeCheckpoint(value.checkpoint)
  if (checkpoint.id !== checkpointId) invalid(label)
  return {
    rewindId: value.rewindId, scope, state: value.state, checkpoint, restoredFiles: value.restoredFiles,
    branchResetTo: value.branchResetTo, conversationHiddenAtNextMessage: value.conversationHiddenAtNextMessage,
  }
}

export function decodeRedoOutcome(value: unknown): { rewindId: string; state: 'redone' } {
  if (!isRecord(value) || !isId(value.rewindId) || value.state !== 'redone') invalid('The redo')
  return { rewindId: value.rewindId, state: 'redone' }
}

// File browser and storage --------------------------------------------------------------------

export type FileEntryType = 'directory' | 'file' | 'symlink' | 'submodule'
export type FileEntry = { name: string; type: FileEntryType; mode: string; size: number | null }
/**
 * `commit` is null for the live working tree (no commit holds that state). Names are exactly as
 * stored (spaces, backslashes and a leading `-` included), so a child's path is the listing's path
 * joined with its name; `omitted` counts entries whose names are not valid UTF-8 (not listed).
 */
export type FileListing = { commit: string | null; path: string; entries: FileEntry[]; truncated: boolean; omitted: number }

/** What the files API reads: a branch or commit, or a conversation's live working tree. */
export type FileSource = { ref: string } | { worktree: string }

const entryTypes = ['directory', 'file', 'symlink', 'submodule'] as const

const sourceCommit = (value: unknown, source: FileSource) => 'worktree' in source ? value === null : isSha(value)

export function decodeFileListing(value: unknown, path: string, source: FileSource): FileListing {
  const label = 'The file listing'
  if (!isRecord(value) || !sourceCommit(value.commit, source) || value.path !== path || typeof value.truncated !== 'boolean'
    || !isCount(value.omitted) || !Array.isArray(value.entries) || value.entries.length > 1000) invalid(label)
  const entries = list(value.entries, entry => {
    if (!isRecord(entry) || !isText(entry.name, 4096) || entry.name.includes('/') || entry.name === '.' || entry.name === '..'
      || !isOneOf(entryTypes, entry.type)
      || typeof entry.mode !== 'string' || !/^[0-7]{6}$/.test(entry.mode) || !(entry.size === null || isCount(entry.size)))
      invalid(label)
    return { name: entry.name, type: entry.type, mode: entry.mode, size: entry.size }
  }, label, entry => entry.name)
  return { commit: value.commit as string | null, path: value.path, entries, truncated: value.truncated, omitted: value.omitted }
}

export type FileContent = { commit: string | null; path: string; size: number; binary: boolean; content: string | null; truncated: boolean }

export function decodeFileContent(value: unknown, path: string, source: FileSource): FileContent {
  if (!isRecord(value) || !sourceCommit(value.commit, source) || value.path !== path || !isCount(value.size) || typeof value.binary !== 'boolean'
    || !(value.content === null ? value.binary : typeof value.content === 'string' && !value.binary)
    || typeof value.truncated !== 'boolean') invalid('The file')
  return { commit: value.commit as string | null, path: value.path, size: value.size, binary: value.binary,
    content: value.content as string | null, truncated: value.truncated }
}

export type StorageMeasurement = {
  historyBytes: number
  worktreeBytes: number
  dependencyBytes: number
  cacheBytes: number
  worktrees: number
  truncated: boolean
  measuredAt: string
}

const storageStates = ['online', 'offline', 'unknown'] as const
export type StorageState = typeof storageStates[number]

/** What the API shows of a stored SMB credential: never the password. */
export type StorageCredentialView = { configured: boolean; username: string | null; domain: string | null }

/** `location` of GET .../storage: where the project lives and whether its share answers now. */
export type StorageLocation = {
  kind: StorageKind
  /** A local project is always online; a share is offline or not yet checked with a `reason`. */
  state: StorageState
  reason: string | null
  checkedAt: string | null
  probeMilliseconds: number | null
  /** The mount source (`server:/export` or `//server/share`), when the helper reported it. */
  source: string | null
  settings: RemoteStorageSettings | null
  /** SMB only. */
  credential: StorageCredentialView | null
  /** The git configuration probed at creation (`core.symlinks`, `core.filemode`, `core.ignorecase`). */
  gitConfig: Record<string, 'true' | 'false'> | null
  differences: string[]
}

const gitConfigKeys = ['core.symlinks', 'core.filemode', 'core.ignorecase'] as const
/** The longest mount source: `[IPv6]:` + a 1,024-character export + `/` + a 1,024-character subdirectory (NFS; SMB is shorter). */
const MAX_STORAGE_SOURCE_LENGTH = MAX_SERVER_LENGTH + 2 + 1 + MAX_STORAGE_PATH_LENGTH + 1 + MAX_STORAGE_PATH_LENGTH
/** A mount failure reason quotes the source and up to 2,048 characters of mount output (StorageHelperProtocol.MaximumDetailLength). */
const MAX_STORAGE_REASON_LENGTH = 8192

export function decodeStorageLocation(value: unknown): StorageLocation {
  const label = 'The storage location'
  if (!isRecord(value) || !isOneOf(storageKinds, value.kind) || !isOneOf(storageStates, value.state) || !isStrings(value.differences, 32)
    || !value.differences.every(item => isText(item, 2000))) invalid(label)
  if (value.kind === 'local') {
    if (value.state !== 'online' || value.reason !== null || value.differences.length > 0) invalid(label)
    return { kind: 'local', state: 'online', reason: null, checkedAt: null, probeMilliseconds: null, source: null, settings: null,
      credential: null, gitConfig: null, differences: [] }
  }
  if (!optionalText(value.reason, MAX_STORAGE_REASON_LENGTH) || (value.state === 'online') !== (value.reason === null)
    || !optionalTimestamp(value.checkedAt) || !(value.probeMilliseconds === null || isCount(value.probeMilliseconds))
    || !optionalText(value.source, MAX_STORAGE_SOURCE_LENGTH)) invalid(label)
  let credential: StorageCredentialView | null = null
  if (value.kind === 'smb') {
    const raw = value.credential
    if (!isRecord(raw) || typeof raw.configured !== 'boolean' || !optionalText(raw.username, 256) || !optionalText(raw.domain, 255)
      || (!raw.configured && (raw.username !== null || raw.domain !== null)) || (raw.configured && raw.username === null)) invalid(label)
    credential = { configured: raw.configured, username: raw.username, domain: raw.domain }
  } else if (value.credential !== null) invalid(label)
  let gitConfig: StorageLocation['gitConfig'] = null
  if (value.gitConfig !== null) {
    const raw = value.gitConfig
    if (!isRecord(raw) || !Object.entries(raw).every(([key, setting]) => isOneOf(gitConfigKeys, key) && (setting === 'true' || setting === 'false')))
      invalid(label)
    gitConfig = { ...raw as Record<string, 'true' | 'false'> }
  }
  return {
    kind: value.kind, state: value.state, reason: value.reason, checkedAt: value.checkedAt, probeMilliseconds: value.probeMilliseconds as number | null,
    source: value.source, settings: decodeStorageSettings(value.settings, value.kind, label), credential, gitConfig,
    differences: [...value.differences],
  }
}

export type StorageReport = {
  location: StorageLocation
  measurement: StorageMeasurement | null
  measuredAt: string | null
  refreshRequested: boolean
  snapshotCount: number
  softQuotaBytes: number
  disk: { totalBytes: number; freeBytes: number } | null
  warnings: CodingDiagnostic[]
}

/** GET /api/projects/{id}/deletion: what keeps the project whatever happens to its conversations, or null. */
export function decodeDeletionCheck(value: unknown): string | null {
  if (!isRecord(value) || !(value.blocker === null || isText(value.blocker, 2000))) invalid('The deletion check')
  return value.blocker as string | null
}

export function decodeStorageReport(value: unknown): StorageReport {
  const label = 'The storage report'
  if (!isRecord(value) || !optionalTimestamp(value.measuredAt) || typeof value.refreshRequested !== 'boolean'
    || !isCount(value.snapshotCount) || !Number.isSafeInteger(value.softQuotaBytes) || (value.softQuotaBytes as number) <= 0)
    invalid(label)
  let measurement: StorageMeasurement | null = null
  if (value.measurement !== null) {
    const raw = value.measurement
    if (!isRecord(raw) || !isCount(raw.historyBytes) || !isCount(raw.worktreeBytes) || !isCount(raw.dependencyBytes)
      || !isCount(raw.cacheBytes) || !isCount(raw.worktrees) || typeof raw.truncated !== 'boolean' || !isTimestamp(raw.measuredAt))
      invalid(label)
    measurement = { historyBytes: raw.historyBytes, worktreeBytes: raw.worktreeBytes, dependencyBytes: raw.dependencyBytes,
      cacheBytes: raw.cacheBytes, worktrees: raw.worktrees, truncated: raw.truncated, measuredAt: raw.measuredAt }
  }
  let disk: StorageReport['disk'] = null
  if (value.disk !== null) {
    const raw = value.disk
    if (!isRecord(raw) || !isCount(raw.totalBytes) || !isCount(raw.freeBytes) || raw.freeBytes > raw.totalBytes) invalid(label)
    disk = { totalBytes: raw.totalBytes, freeBytes: raw.freeBytes }
  }
  return {
    location: decodeStorageLocation(value.location), measurement, measuredAt: value.measuredAt, refreshRequested: value.refreshRequested, snapshotCount: value.snapshotCount,
    softQuotaBytes: value.softQuotaBytes as number, disk, warnings: list(value.warnings, decodeDiagnostic, label, item => item.id),
  }
}

// GitHub upstream and pull requests (docs/upstream.md) -----------------------------------------

export type UpstreamFetch = {
  at: string
  status: string | null
  error: string | null
  upstreamCommit: string | null
  localCommit: string | null
  nextAt: string | null
}

export type UpstreamView = {
  projectId: string
  configured: boolean
  url: string | null
  repositoryOwner: string | null
  repositoryName: string | null
  defaultBranch: string | null
  branchPrefix: string | null
  defaultBranchPrefix: string
  autoUpdatePullRequests: boolean
  fetchIntervalSeconds: number | null
  credentialConfigured: boolean
  credentialUsable: boolean
  credentialUpdatedAt: string | null
  credentialExpiresAt: string | null
  credentialStorageAvailable: boolean
  revision: number | null
  lastFetch: UpstreamFetch | null
}

/** GitHubRepository.IsOwner / IsName: the parts of the repository address the server stores. */
const githubOwner = /^[A-Za-z0-9](?:[A-Za-z0-9]|-(?=[A-Za-z0-9])){0,38}$/
const isGithubName = (value: unknown): value is string => typeof value === 'string' && /^[A-Za-z0-9._-]{1,100}$/.test(value)
  && value !== '.' && value !== '..' && !value.toLowerCase().endsWith('.git')

/**
 * The upstream's `url` is a link the settings open, so it must be exactly the address the server
 * derives from the stored owner and name (GitHubRepository.WebUrl), and absent with them.
 */
function isUpstreamAddress(value: Record<string, unknown>): boolean {
  if (!value.configured) return value.url === null && value.repositoryOwner === null && value.repositoryName === null
  return typeof value.repositoryOwner === 'string' && githubOwner.test(value.repositoryOwner) && isGithubName(value.repositoryName)
    && value.url === `https://github.com/${value.repositoryOwner}/${value.repositoryName}`
}

export function decodeUpstream(value: unknown, projectId: string): UpstreamView {
  const label = 'The GitHub upstream'
  if (!isRecord(value) || value.projectId !== projectId || typeof value.configured !== 'boolean' || !isUpstreamAddress(value)
    || !optionalText(value.url, 300) || !optionalText(value.repositoryOwner, 39) || !optionalText(value.repositoryName, 100)
    || !optionalText(value.defaultBranch, 200) || !optionalText(value.branchPrefix, 100) || !isText(value.defaultBranchPrefix, 100)
    || typeof value.autoUpdatePullRequests !== 'boolean'
    || !(value.fetchIntervalSeconds === null || Number.isSafeInteger(value.fetchIntervalSeconds)
      && (value.fetchIntervalSeconds as number) >= 60 && (value.fetchIntervalSeconds as number) <= 86_400)
    || typeof value.credentialConfigured !== 'boolean' || typeof value.credentialUsable !== 'boolean'
    || (value.credentialUsable && !value.credentialConfigured)
    || !optionalTimestamp(value.credentialUpdatedAt) || !optionalTimestamp(value.credentialExpiresAt)
    || typeof value.credentialStorageAvailable !== 'boolean'
    || !(value.revision === null || Number.isSafeInteger(value.revision) && (value.revision as number) >= 1)
    || value.configured !== (value.revision !== null) || value.configured !== (value.url !== null)) invalid(label)
  let lastFetch: UpstreamFetch | null = null
  if (value.lastFetch !== null) {
    const raw = value.lastFetch
    if (!isRecord(raw) || !isTimestamp(raw.at) || !optionalText(raw.status, 64) || !optionalText(raw.error, 4000)
      || !optionalSha(raw.upstreamCommit) || !optionalSha(raw.localCommit) || !optionalTimestamp(raw.nextAt)) invalid(label)
    lastFetch = { at: raw.at, status: raw.status as string | null, error: raw.error as string | null,
      upstreamCommit: raw.upstreamCommit as string | null, localCommit: raw.localCommit as string | null, nextAt: raw.nextAt as string | null }
  }
  return {
    projectId: value.projectId, configured: value.configured, url: value.url, repositoryOwner: value.repositoryOwner,
    repositoryName: value.repositoryName, defaultBranch: value.defaultBranch, branchPrefix: value.branchPrefix,
    defaultBranchPrefix: value.defaultBranchPrefix, autoUpdatePullRequests: value.autoUpdatePullRequests,
    fetchIntervalSeconds: value.fetchIntervalSeconds as number | null, credentialConfigured: value.credentialConfigured,
    credentialUsable: value.credentialUsable, credentialUpdatedAt: value.credentialUpdatedAt,
    credentialExpiresAt: value.credentialExpiresAt, credentialStorageAvailable: value.credentialStorageAvailable,
    revision: value.revision as number | null, lastFetch,
  }
}

export type CredentialAction = 'keep' | 'replace' | 'remove'

export type UpstreamDraft = {
  url: string
  defaultBranch: string
  branchPrefix: string
  autoUpdatePullRequests: boolean
  fetchIntervalSeconds: number | null
  credentialAction: CredentialAction
  token: string
}

export const upstreamDraft = (view: UpstreamView): UpstreamDraft => ({
  url: view.url ?? '', defaultBranch: view.defaultBranch ?? '', branchPrefix: view.branchPrefix ?? '',
  autoUpdatePullRequests: view.autoUpdatePullRequests, fetchIntervalSeconds: view.fetchIntervalSeconds,
  credentialAction: view.credentialConfigured ? 'keep' : 'replace', token: '',
})

/** PUT /api/projects/{id}/upstream. The token is sent only with action `replace` and never kept.
 * With no saved token the form offers only a new one, which is optional (a public repository
 * syncs anonymously): left blank, the request keeps the absent token. */
export function upstreamRequestBody(draft: UpstreamDraft, expectedRevision: number | null, credentialConfigured = true) {
  const url = draft.url.trim()
  if (!githubUrl.test(url)) throw new Error('Enter the repository as https://github.com/OWNER/REPOSITORY.')
  const defaultBranch = draft.defaultBranch.trim()
  const branchPrefix = draft.branchPrefix.trim()
  if (branchPrefix !== '' && !branchPrefix.endsWith('/')) throw new Error('The branch prefix must end with “/”.')
  if (draft.fetchIntervalSeconds !== null && !(Number.isSafeInteger(draft.fetchIntervalSeconds)
    && draft.fetchIntervalSeconds >= 60 && draft.fetchIntervalSeconds <= 86_400))
    throw new Error('The fetch interval must be from 1 minute to 24 hours, or manual.')
  const credentialAction = !credentialConfigured && draft.credentialAction === 'replace' && draft.token.trim() === ''
    ? 'keep' : draft.credentialAction
  if (credentialAction === 'replace' && draft.token.trim() === '') throw new Error('Paste the new token, or keep the saved one.')
  if (/\s/.test(draft.token.trim())) throw new Error('A token contains no spaces or line breaks.')
  return {
    expectedRevision, url, defaultBranch: defaultBranch === '' ? null : defaultBranch,
    branchPrefix: branchPrefix === '' ? null : branchPrefix, autoUpdatePullRequests: draft.autoUpdatePullRequests,
    fetchIntervalSeconds: draft.fetchIntervalSeconds, credentialAction,
    ...(credentialAction === 'replace' ? { token: draft.token.trim() } : {}),
  }
}

export type UpstreamSyncResult = {
  status: 'up_to_date' | 'fast_forwarded' | 'diverged'
  upstreamCommit: string
  localCommit: string | null
  message: string
}

export function decodeUpstreamSync(value: unknown): UpstreamSyncResult {
  if (!isRecord(value) || !isOneOf(['up_to_date', 'fast_forwarded', 'diverged'] as const, value.status) || !isSha(value.upstreamCommit)
    || !optionalSha(value.localCommit) || !isText(value.message, 4000)) invalid('The upstream sync')
  return { status: value.status, upstreamCommit: value.upstreamCommit, localCommit: value.localCommit as string | null, message: value.message }
}

export type PullRequestError = { code: string; message: string | null }

const checkStates = ['pending', 'success', 'failure', 'neutral', 'none', 'unavailable'] as const
export type CheckState = typeof checkStates[number]

/** CI results of the pull request's head commit (commit statuses and check runs); null until read for it. */
export type PullRequestChecks = { state: CheckState; total: number; failed: number; partial: boolean }

export type PullRequest = {
  conversationId: string
  projectId: string
  remoteBranch: string
  number: number | null
  url: string | null
  state: typeof pullRequestStates[number] | null
  headCommit: string | null
  mergeCommit: string | null
  mergedAt: string | null
  closedAt: string | null
  pushedCommit: string | null
  pushedAt: string | null
  forcedAt: string | null
  pendingCommit: string | null
  pushError: PullRequestError | null
  pollError: PullRequestError | null
  mergeSettled: boolean
  checks: PullRequestChecks | null
}

function decodeChecks(value: unknown): PullRequestChecks | null {
  if (value === null) return null
  if (!isRecord(value) || !isOneOf(checkStates, value.state) || !isCount(value.total) || !isCount(value.failed)
    || value.failed > value.total || typeof value.partial !== 'boolean'
    || (value.state === 'failure') !== (value.failed > 0) || (value.state === 'none' || value.state === 'unavailable') !== (value.total === 0)
    || (value.state === 'unavailable' && !value.partial)) invalid('The pull request')
  return { state: value.state, total: value.total, failed: value.failed, partial: value.partial }
}

function decodePullRequestError(value: unknown): PullRequestError | null {
  if (value === null) return null
  if (!isRecord(value) || typeof value.code !== 'string' || !/^[a-z][a-z0-9_]{0,63}$/.test(value.code)
    || !optionalText(value.message, 4000)) invalid('The pull request')
  return { code: value.code, message: value.message }
}

function decodePullRequest(value: unknown, conversationId: string): PullRequest | null {
  if (value === null) return null
  const label = 'The pull request'
  if (!isRecord(value) || value.conversationId !== conversationId || !isId(value.projectId) || !isText(value.remoteBranch, 200)
    || !(value.number === null || Number.isSafeInteger(value.number) && (value.number as number) > 0)
    || !(value.url === null || typeof value.url === 'string' && pullRequestUrl.test(value.url))
    || !(value.state === null || isOneOf(pullRequestStates, value.state))
    || (value.state !== null) !== (value.number !== null) || (value.number !== null) !== (value.url !== null)
    || !optionalSha(value.headCommit) || !optionalSha(value.mergeCommit) || !optionalTimestamp(value.mergedAt)
    || !optionalTimestamp(value.closedAt) || !optionalSha(value.pushedCommit) || !optionalTimestamp(value.pushedAt)
    || !optionalTimestamp(value.forcedAt) || !optionalSha(value.pendingCommit) || typeof value.mergeSettled !== 'boolean')
    invalid(label)
  return {
    conversationId: value.conversationId, projectId: value.projectId, remoteBranch: value.remoteBranch,
    number: value.number as number | null, url: value.url as string | null, state: value.state,
    headCommit: value.headCommit as string | null, mergeCommit: value.mergeCommit as string | null, mergedAt: value.mergedAt,
    closedAt: value.closedAt, pushedCommit: value.pushedCommit as string | null, pushedAt: value.pushedAt,
    forcedAt: value.forcedAt, pendingCommit: value.pendingCommit as string | null,
    pushError: decodePullRequestError(value.pushError), pollError: decodePullRequestError(value.pollError),
    mergeSettled: value.mergeSettled, checks: decodeChecks(value.checks),
  }
}

export function decodePullRequestRead(value: unknown, conversationId: string): PullRequest | null {
  if (!isRecord(value) || !('pullRequest' in value)) invalid('The pull request')
  return decodePullRequest(value.pullRequest, conversationId)
}

export type PullRequestOpened = { pullRequest: PullRequest; created: boolean; push: 'created' | 'fast_forwarded' | 'forced' | 'up_to_date' }

export function decodePullRequestOpened(value: unknown, conversationId: string): PullRequestOpened {
  if (!isRecord(value) || typeof value.created !== 'boolean'
    || !isOneOf(['created', 'fast_forwarded', 'forced', 'up_to_date'] as const, value.push)) invalid('The pull request')
  const pullRequest = decodePullRequest(value.pullRequest, conversationId)
  if (pullRequest === null || pullRequest.state === null) invalid('The pull request')
  return { pullRequest, created: value.created, push: value.push }
}

// Project terminals ---------------------------------------------------------------------------

/** CodingTerminalService.PerConversationLimit. */
export const MAX_CODING_TERMINALS = 2
/** CodingTerminalService.MaxInputBytes: the decoded bytes of one input request. */
export const MAX_TERMINAL_INPUT_BYTES = 16 * 1024
const terminalStates = ['starting', 'open', 'unsettled'] as const

export type CodingTerminalEntry = { id: string; mode: CodingMode; createdAt: string; cleanupError: string | null }

function decodeTerminalEntry(value: unknown): CodingTerminalEntry {
  if (!isRecord(value) || !isId(value.id) || !isOneOf(modes, value.mode) || !isTimestamp(value.createdAt)
    || !optionalText(value.cleanupError, 1000)) invalid('The terminal')
  return { id: value.id, mode: value.mode, createdAt: value.createdAt, cleanupError: value.cleanupError }
}

export type CodingTerminalSession = {
  sessionId: string
  status: InteractiveTerminalStatus
  exitCode: number | null
  outputBytes: number
  rows: number
  columns: number
  startedAt: string
  completedAt: string | null
  error: string | null
}

/** GET/POST /api/conversations/{id}/terminals (CodingTerminalView). */
export type CodingTerminal = {
  id: string
  mode: CodingMode
  readOnly: boolean
  state: typeof terminalStates[number]
  createdAt: string
  cleanupError: string | null
  session: CodingTerminalSession | null
}

const isDimension = (value: unknown): value is number => Number.isInteger(value) && (value as number) >= 1 && (value as number) <= 500

function decodeTerminalSession(value: unknown): CodingTerminalSession {
  if (!isRecord(value) || !isId(value.sessionId) || !isOneOf(interactiveTerminalStatuses, value.status)
    || !(value.exitCode === null || Number.isSafeInteger(value.exitCode)) || !isCount(value.outputBytes)
    || !isDimension(value.rows) || !isDimension(value.columns) || !isTimestamp(value.startedAt)
    || !optionalTimestamp(value.completedAt) || !(value.error === null || typeof value.error === 'string'))
    invalid('The terminal session')
  return { sessionId: value.sessionId, status: value.status, exitCode: value.exitCode as number | null,
    outputBytes: value.outputBytes, rows: value.rows, columns: value.columns, startedAt: value.startedAt,
    completedAt: value.completedAt, error: value.error as string | null }
}

export function decodeCodingTerminal(value: unknown): CodingTerminal {
  if (!isRecord(value) || !isId(value.id) || !isOneOf(modes, value.mode) || typeof value.readOnly !== 'boolean'
    || value.readOnly !== (value.mode === 'plan') || !isOneOf(terminalStates, value.state) || !isTimestamp(value.createdAt)
    || !optionalText(value.cleanupError, 1000)) invalid('The terminal')
  // An open terminal carries its session. A starting or unsettled one may still carry the session it is
  // leaving or reaching (CodingTerminalService.View reads the entry and the runtime apart); it is not shown.
  if (value.state === 'open' && value.session === null) invalid('The terminal')
  const session = value.state === 'open' ? decodeTerminalSession(value.session) : null
  if (value.state !== 'open' && value.session !== null) decodeTerminalSession(value.session)
  return { id: value.id, mode: value.mode, readOnly: value.readOnly, state: value.state, createdAt: value.createdAt,
    cleanupError: value.cleanupError, session }
}

export function decodeCodingTerminals(value: unknown): CodingTerminal[] {
  return list(value, decodeCodingTerminal, 'The terminals', item => item.id)
}

/** Base64 of UTF-8 terminal input for POST .../terminals/{id}/input. */
export function terminalInputBody(bytes: Uint8Array): { data: string } {
  if (bytes.length === 0 || bytes.length > MAX_TERMINAL_INPUT_BYTES) throw new RangeError('Terminal input is out of bounds.')
  let binary = ''
  for (const byte of bytes) binary += String.fromCharCode(byte)
  return { data: btoa(binary) }
}

// Project-wide diagnostics (docs/api.md) ---------------------------------

/** ProjectDiagnosticsEndpoints.MaximumLimit: the most problems one page may carry. */
const MAX_PROBLEMS_PAGE = 500
/** The largest check list a response carries (packs × checks, bounded by the server). */
const MAX_PROBLEM_CHECKS = 128
/** ProjectDiagnostics.MaximumPathLength / MaximumMessageLength / MaximumLabelLength. */
const MAX_PROBLEM_PATH_LENGTH = 1024
const MAX_PROBLEM_MESSAGE_LENGTH = 500
const MAX_PROBLEM_LABEL_LENGTH = 100
/** ProjectDiagnosticsCursor.Decode: base64url without padding, at most 2,048 characters. */
const problemsCursorPattern = /^[A-Za-z0-9_-]{1,2048}$/
const problemCheckPattern = /^[a-z][a-z0-9_.-]{0,63}$/
const problemIdPattern = /^[0-9]{1,20}$/

const problemSeverities = ['error', 'warning', 'information', 'hint'] as const
export type ProblemSeverity = typeof problemSeverities[number]
/** The page filter: errors only, errors and warnings, or every severity. */
export type ProblemsFilter = 'error' | 'warning' | 'all'
const problemActivities = ['idle', 'queued', 'running'] as const
/** The server scheduler's in-memory state for the conversation's worktree. */
export type ProblemsActivity = typeof problemActivities[number]
const problemCheckStatuses = ['ok', 'timeout', 'failed', 'unavailable', 'skipped'] as const
export type ProblemCheckStatus = typeof problemCheckStatuses[number]
const problemCoverages = ['root', 'files', 'open_files'] as const
/** The pseudo-check of the running language servers' already-known diagnostics. */
export const LANGUAGE_SERVER_CHECK = 'language-server'

export type ProblemTotals = Record<ProblemSeverity, number>

export type ProblemsAnalysis = {
  /** `stale`: files changed since it was analysed, or some check's results are older. */
  state: 'current' | 'stale'
  commit: string
  uncommittedChanges: boolean
  analyzedAt: string
  filesChangedSince: boolean
  revision: number
  files: number
  totals: ProblemTotals
}

export type ProblemCheck = {
  pack: string
  check: string
  status: ProblemCheckStatus
  message: string | null
  attemptedAt: string
  durationMs: number
  /** When its kept results were produced; null when it never produced any. */
  analyzedAt: string | null
  current: boolean
  coverage: typeof problemCoverages[number] | null
  analyzedFiles: number | null
  truncated: boolean
  totals: ProblemTotals
}

/** `line`/`column` are 1-based; 0 means no position. */
export type Problem = {
  id: string
  severity: ProblemSeverity
  line: number
  column: number
  message: string
  source: string | null
  code: string | null
  pack: string
  check: string
}

export type ProblemFile = { path: string; problems: Problem[] }

/** GET /api/conversations/{id}/project-diagnostics: one page of the cached problems with every check's state. */
export type ProjectProblems = {
  /** False: no installed language pack applies to this project. */
  applies: boolean
  activity: ProblemsActivity
  /** Null when nothing applies or nothing was analysed yet (then there are no checks or files). */
  analysis: ProblemsAnalysis | null
  checks: ProblemCheck[]
  files: ProblemFile[]
  nextCursor: string | null
}

const isPackId = (value: unknown): value is string => typeof value === 'string' && LANGUAGE_PACK_ID_PATTERN.test(value)
const isCheckId = (value: unknown): value is string => typeof value === 'string' && problemCheckPattern.test(value)

function decodeProblemTotals(value: unknown, label: string): ProblemTotals {
  if (!isRecord(value) || !problemSeverities.every(severity => isCount(value[severity]))) invalid(label)
  return { error: value.error as number, warning: value.warning as number, information: value.information as number, hint: value.hint as number }
}

function decodeProblemsAnalysis(value: unknown, label: string): ProblemsAnalysis | null {
  if (value === null) return null
  if (!isRecord(value) || !isOneOf(['current', 'stale'] as const, value.state) || !isSha(value.commit)
    || typeof value.uncommittedChanges !== 'boolean' || !isTimestamp(value.analyzedAt) || typeof value.filesChangedSince !== 'boolean'
    || (value.filesChangedSince && value.state !== 'stale') || !isRevision(value.revision) || !isCount(value.files)) invalid(label)
  return { state: value.state, commit: value.commit, uncommittedChanges: value.uncommittedChanges, analyzedAt: value.analyzedAt,
    filesChangedSince: value.filesChangedSince, revision: value.revision, files: value.files, totals: decodeProblemTotals(value.totals, label) }
}

function decodeProblemCheck(value: unknown, label: string): ProblemCheck {
  if (!isRecord(value) || !isPackId(value.pack) || !isCheckId(value.check) || !isOneOf(problemCheckStatuses, value.status)
    || !optionalText(value.message, 1000) || !isTimestamp(value.attemptedAt) || !isCount(value.durationMs)
    || !optionalTimestamp(value.analyzedAt) || typeof value.current !== 'boolean'
    || !(value.coverage === null || isOneOf(problemCoverages, value.coverage))
    || !(value.analyzedFiles === null || isCount(value.analyzedFiles)) || typeof value.truncated !== 'boolean') invalid(label)
  return { pack: value.pack, check: value.check, status: value.status, message: value.message, attemptedAt: value.attemptedAt,
    durationMs: value.durationMs, analyzedAt: value.analyzedAt, current: value.current, coverage: value.coverage,
    analyzedFiles: value.analyzedFiles as number | null, truncated: value.truncated, totals: decodeProblemTotals(value.totals, label) }
}

function decodeProblem(value: unknown, label: string): Problem {
  if (!isRecord(value) || typeof value.id !== 'string' || !problemIdPattern.test(value.id) || !isOneOf(problemSeverities, value.severity)
    || !isCount(value.line) || !isCount(value.column) || !isText(value.message, MAX_PROBLEM_MESSAGE_LENGTH)
    || !optionalText(value.source, MAX_PROBLEM_LABEL_LENGTH) || !optionalText(value.code, MAX_PROBLEM_LABEL_LENGTH)
    || !isPackId(value.pack) || !isCheckId(value.check)) invalid(label)
  return { id: value.id, severity: value.severity, line: value.line, column: value.column, message: value.message,
    source: value.source, code: value.code, pack: value.pack, check: value.check }
}

/** `limit` is the page size the request asked for: a page never carries more problems. */
export function decodeProjectProblems(value: unknown, limit: number): ProjectProblems {
  const label = 'The project problems'
  if (!isRecord(value) || typeof value.applies !== 'boolean' || !isOneOf(problemActivities, value.activity)
    || !Array.isArray(value.checks) || value.checks.length > MAX_PROBLEM_CHECKS || !Array.isArray(value.files) || value.files.length > limit
    || !(value.nextCursor === null || typeof value.nextCursor === 'string' && problemsCursorPattern.test(value.nextCursor))) invalid(label)
  const analysis = decodeProblemsAnalysis(value.analysis, label)
  // Nothing applies, or nothing was analysed yet: no checks, problems or further pages.
  if ((!value.applies && analysis !== null)
    || (analysis === null && (value.checks.length > 0 || value.files.length > 0 || value.nextCursor !== null))) invalid(label)
  const checks = list(value.checks, item => decodeProblemCheck(item, label), label, item => `${item.pack}/${item.check}`)
  let count = 0
  const files = list(value.files, item => {
    if (!isRecord(item) || !isText(item.path, MAX_PROBLEM_PATH_LENGTH) || !Array.isArray(item.problems) || item.problems.length === 0
      || (count += item.problems.length) > limit) invalid(label)
    return { path: item.path, problems: item.problems.map(problem => decodeProblem(problem, label)) }
  }, label, item => item.path)
  if (new Set(files.flatMap(file => file.problems.map(problem => problem.id))).size !== count) invalid(label)
  return { applies: value.applies, activity: value.activity, analysis, checks, files, nextCursor: value.nextCursor as string | null }
}

/** POST .../project-diagnostics/analyze (202): the scheduler's state after the request; `idle` means it could not be queued. */
export function decodeProblemsAnalyze(value: unknown): ProblemsActivity {
  if (!isRecord(value) || !isOneOf(problemActivities, value.activity)) invalid('The analysis request')
  return value.activity
}

// Paths ---------------------------------------------------------------------------------------

const segment = encodeURIComponent
const sourceQuery = (source: FileSource) =>
  'worktree' in source ? `ref=worktree&conversationId=${segment(source.worktree)}` : `ref=${segment(source.ref)}`

export const codingPaths = {
  projects: '/api/projects',
  project: (projectId: string) => `/api/projects/${segment(projectId)}`,
  projectDeletion: (projectId: string) => `/api/projects/${segment(projectId)}/deletion`,
  conversations: (projectId: string) => `/api/projects/${segment(projectId)}/conversations`,
  files: (projectId: string, path: string, source: FileSource) =>
    `/api/projects/${segment(projectId)}/files?path=${segment(path)}&${sourceQuery(source)}`,
  file: (projectId: string, path: string, source: FileSource) =>
    `/api/projects/${segment(projectId)}/file?path=${segment(path)}&${sourceQuery(source)}`,
  defaultBranch: (projectId: string) => `/api/projects/${segment(projectId)}/default-branch`,
  /** `check` probes a remote share now (Check now); `measure` also schedules a storage measurement (Measure now). */
  storage: (projectId: string, refresh: 'check' | 'measure' | null = null) =>
    `/api/projects/${segment(projectId)}/storage${refresh === null ? '' : refresh === 'check' ? '?refresh=true&measure=false' : '?refresh=true'}`,
  upstream: (projectId: string) => `/api/projects/${segment(projectId)}/upstream`,
  upstreamSync: (projectId: string) => `/api/projects/${segment(projectId)}/upstream/sync`,
  coding: (conversationId: string) => `/api/conversations/${segment(conversationId)}/coding`,
  /** The workspace files a chat could bring into a new project. */
  projectSources: (conversationId: string) => `/api/conversations/${segment(conversationId)}/project-sources`,
  mode: (conversationId: string) => `/api/conversations/${segment(conversationId)}/coding/mode`,
  checkpoints: (conversationId: string, before?: number) =>
    `/api/conversations/${segment(conversationId)}/checkpoints?limit=50${before === undefined ? '' : `&before=${before}`}`,
  /** POST: the user's milestone. */
  milestones: (conversationId: string) => `/api/conversations/${segment(conversationId)}/checkpoints`,
  checkpointDiff: (conversationId: string, checkpointId: string) =>
    `/api/conversations/${segment(conversationId)}/checkpoints/${segment(checkpointId)}/diff?maxBytes=${MAX_DIFF_BYTES}`,
  diff: (conversationId: string, base: 'base' | 'head', options: { path?: string } = {}) =>
    `/api/conversations/${segment(conversationId)}/diff?base=${base}&maxBytes=${MAX_DIFF_BYTES}`
      + (options.path === undefined ? '' : `&path=${segment(options.path)}`),
  sync: (conversationId: string) => `/api/conversations/${segment(conversationId)}/coding/sync`,
  rewind: (conversationId: string) => `/api/conversations/${segment(conversationId)}/rewind`,
  redo: (conversationId: string) => `/api/conversations/${segment(conversationId)}/rewind/redo`,
  pullRequest: (conversationId: string) => `/api/conversations/${segment(conversationId)}/pull-request`,
  parkedBranch: (conversationId: string, memberId: string) =>
    `/api/conversations/${segment(conversationId)}/parked-branches/${segment(memberId)}`,
  parkedDiff: (conversationId: string, memberId: string) =>
    `/api/conversations/${segment(conversationId)}/parked-branches/${segment(memberId)}/diff?maxBytes=${MAX_DIFF_BYTES}`,
  parkedMerge: (conversationId: string, memberId: string) =>
    `/api/conversations/${segment(conversationId)}/parked-branches/${segment(memberId)}/merge`,
  terminals: (conversationId: string) => `/api/conversations/${segment(conversationId)}/terminals`,
  terminal: (conversationId: string, terminalId: string) =>
    `/api/conversations/${segment(conversationId)}/terminals/${segment(terminalId)}`,
  terminalInput: (conversationId: string, terminalId: string) =>
    `/api/conversations/${segment(conversationId)}/terminals/${segment(terminalId)}/input`,
  terminalResize: (conversationId: string, terminalId: string) =>
    `/api/conversations/${segment(conversationId)}/terminals/${segment(terminalId)}/resize`,
  terminalEvents: (conversationId: string, terminalId: string, offset: number) =>
    `/api/conversations/${segment(conversationId)}/terminals/${segment(terminalId)}/events?offset=${offset}`,
  projectDiagnostics: (conversationId: string, { severity, limit, cursor, path }: { severity: ProblemsFilter; limit: number;
    cursor?: string; path?: string }) => {
    if (!Number.isSafeInteger(limit) || limit < 1 || limit > MAX_PROBLEMS_PAGE) throw new RangeError('The problems page size is out of bounds.')
    return `/api/conversations/${segment(conversationId)}/project-diagnostics?severity=${severity}&limit=${limit}`
      + (path === undefined ? '' : `&path=${segment(path)}`) + (cursor === undefined ? '' : `&cursor=${segment(cursor)}`)
  },
  projectDiagnosticsAnalyze: (conversationId: string) => `/api/conversations/${segment(conversationId)}/project-diagnostics/analyze`,
} as const
