import { compactByteCount } from './byteCount.ts'
import { LANGUAGE_PACK_ID_PATTERN } from './codingApi.ts'
import { isOneOf, isRecord } from './jsonValues.ts'

/** Installation-wide language packs on the shared tools volume (GET /api/language-packs). */
export type LanguagePackComponent = {
  id: string
  name: string
  version: string
  licence: string
  licenceUrl: string
  sourceUrl: string
  bytes: number
  sha256: string
}
export type LanguagePackPhase = 'queued' | 'downloading' | 'verifying' | 'extracting' | 'publishing' | 'removing'
export type LanguagePackOperation = {
  kind: 'install' | 'uninstall'
  version: string
  startedAt: string
  phase: LanguagePackPhase
  component: string | null
  bytesDone: number
  bytesTotal: number
}
export type LanguagePack = {
  id: string
  language: string
  version: string
  summary: string
  fileTypes: string[]
  features: { diagnostics: boolean; navigation: boolean; formatter: string | null; linters: string[] }
  requires: Array<{ name: string; path: string }>
  downloadBytes: number
  components: LanguagePackComponent[]
  defaultIgnores: string[]
  notes: string
  /** The language server's idle grace in seconds (installed version's manifest when installed), or null for the runtime default. */
  idleSeconds: number | null
  /** `installedAt` null: the pack is published, but its install was not recorded (a step after the publish failed). */
  installed: { version: string; installedAt: string | null; current: boolean } | null
  operation: LanguagePackOperation | null
  lastError: { message: string; at: string } | null
}
export type LanguagePackCatalog = {
  toolsVolume: { available: boolean; error: string | null }
  packs: LanguagePack[]
}
export type LanguagePackSessionState = 'starting' | 'ready' | 'restarting' | 'failed' | 'stopping'
export type LanguagePackSession = {
  packId: string
  packVersion: string
  /** What the session serves: an agent's workspace or a coding conversation's worktree. */
  root: 'agent' | 'worktree'
  agentId: string
  state: LanguagePackSessionState
  rssBytes: number | null
  startedAt: string
  lastUsedAt: string
  restarts: number
  openDocuments: number
  error: string | null
}
export type LanguagePackRuntime = {
  status: 'available' | 'unavailable' | 'stopped'
  error: string | null
  limits: { maxSessions: number; memoryBudgetBytes: number; idleSeconds: number } | null
  sessions: LanguagePackSession[]
}

/** Operation status refresh cadence while any pack has an operation in progress. */
export const LANGUAGE_PACK_POLL_MILLISECONDS = 1_500

const phases: readonly LanguagePackPhase[] = ['queued', 'downloading', 'verifying', 'extracting', 'publishing', 'removing']
const sessionStates: readonly LanguagePackSessionState[] = ['starting', 'ready', 'restarting', 'failed', 'stopping']
const sha256 = /^[0-9a-f]{64}$/i

// Each failure names the offending field so a contract mismatch is diagnosable;
// no partial catalog is ever returned.
function fail(path: string): never {
  throw new Error(`Invalid language pack response: ${path}.`)
}
function record(value: unknown, path: string): Record<string, unknown> {
  return isRecord(value) ? value : fail(path)
}
function text(value: unknown, path: string): string {
  return typeof value === 'string' ? value : fail(path)
}
function name(value: unknown, path: string): string {
  return typeof value === 'string' && value.trim().length > 0 ? value : fail(path)
}
function optionalText(value: unknown, path: string): string | null {
  return value === null ? null : text(value, path)
}
function flag(value: unknown, path: string): boolean {
  return typeof value === 'boolean' ? value : fail(path)
}
function count(value: unknown, path: string): number {
  return typeof value === 'number' && Number.isSafeInteger(value) && value >= 0 ? value : fail(path)
}
function positive(value: unknown, path: string): number {
  return count(value, path) > 0 ? value as number : fail(path)
}
function timestamp(value: unknown, path: string): string {
  return typeof value === 'string' && Number.isFinite(Date.parse(value)) ? value : fail(path)
}
function names(value: unknown, path: string): string[] {
  if (!Array.isArray(value)) fail(path)
  return value.map((item, index) => name(item, `${path}[${index}]`))
}
function oneOf<T extends string>(value: unknown, options: readonly T[], path: string): T {
  return isOneOf(options, value) ? value : fail(path)
}
/** Rendered as a link target, so only absolute web URLs are accepted (never javascript: or data:). */
function webUrl(value: unknown, path: string): string {
  if (typeof value !== 'string') fail(path)
  let protocol: string
  try { protocol = new URL(value).protocol } catch { fail(path) }
  return protocol === 'https:' || protocol === 'http:' ? value : fail(path)
}

function readComponent(value: unknown, path: string): LanguagePackComponent {
  const c = record(value, path)
  return {
    id: name(c.id, `${path}.id`),
    name: name(c.name, `${path}.name`),
    version: name(c.version, `${path}.version`),
    licence: name(c.licence, `${path}.licence`),
    licenceUrl: webUrl(c.licenceUrl, `${path}.licenceUrl`),
    sourceUrl: webUrl(c.sourceUrl, `${path}.sourceUrl`),
    bytes: count(c.bytes, `${path}.bytes`),
    sha256: typeof c.sha256 === 'string' && sha256.test(c.sha256) ? c.sha256 : fail(`${path}.sha256`),
  }
}

function readOperation(value: unknown, path: string): LanguagePackOperation | null {
  if (value === null) return null
  const o = record(value, path)
  const operation: LanguagePackOperation = {
    kind: oneOf(o.kind, ['install', 'uninstall'] as const, `${path}.kind`),
    version: name(o.version, `${path}.version`),
    startedAt: timestamp(o.startedAt, `${path}.startedAt`),
    phase: oneOf(o.phase, phases, `${path}.phase`),
    component: o.component === null ? null : name(o.component, `${path}.component`),
    bytesDone: count(o.bytesDone, `${path}.bytesDone`),
    bytesTotal: count(o.bytesTotal, `${path}.bytesTotal`),
  }
  if (operation.bytesDone > operation.bytesTotal) fail(`${path}.bytesDone`)
  return operation
}

function readPack(value: unknown, path: string): LanguagePack {
  const p = record(value, path)
  const features = record(p.features, `${path}.features`)
  if (!Array.isArray(p.requires)) fail(`${path}.requires`)
  if (!Array.isArray(p.components)) fail(`${path}.components`)
  const installed = p.installed === null ? null : record(p.installed, `${path}.installed`)
  const lastError = p.lastError === null ? null : record(p.lastError, `${path}.lastError`)
  return {
    id: typeof p.id === 'string' && LANGUAGE_PACK_ID_PATTERN.test(p.id) ? p.id : fail(`${path}.id`),
    language: name(p.language, `${path}.language`),
    version: name(p.version, `${path}.version`),
    summary: text(p.summary, `${path}.summary`),
    fileTypes: names(p.fileTypes, `${path}.fileTypes`),
    features: {
      diagnostics: flag(features.diagnostics, `${path}.features.diagnostics`),
      navigation: flag(features.navigation, `${path}.features.navigation`),
      formatter: features.formatter === null ? null : name(features.formatter, `${path}.features.formatter`),
      linters: names(features.linters, `${path}.features.linters`),
    },
    requires: p.requires.map((item, index) => {
      const r = record(item, `${path}.requires[${index}]`)
      return { name: name(r.name, `${path}.requires[${index}].name`), path: name(r.path, `${path}.requires[${index}].path`) }
    }),
    downloadBytes: count(p.downloadBytes, `${path}.downloadBytes`),
    components: p.components.map((item, index) => readComponent(item, `${path}.components[${index}]`)),
    defaultIgnores: names(p.defaultIgnores, `${path}.defaultIgnores`),
    notes: text(p.notes, `${path}.notes`),
    idleSeconds: p.idleSeconds === null ? null : positive(p.idleSeconds, `${path}.idleSeconds`),
    installed: installed && {
      version: name(installed.version, `${path}.installed.version`),
      installedAt: installed.installedAt === null ? null : timestamp(installed.installedAt, `${path}.installed.installedAt`),
      current: flag(installed.current, `${path}.installed.current`),
    },
    operation: readOperation(p.operation, `${path}.operation`),
    lastError: lastError && {
      message: name(lastError.message, `${path}.lastError.message`),
      at: timestamp(lastError.at, `${path}.lastError.at`),
    },
  }
}

export function readLanguagePackCatalog(value: unknown): LanguagePackCatalog {
  const body = record(value, 'body')
  const volume = record(body.toolsVolume, 'toolsVolume')
  if (!Array.isArray(body.packs)) fail('packs')
  const packs = body.packs.map((item, index) => readPack(item, `packs[${index}]`))
  if (new Set(packs.map(pack => pack.id)).size !== packs.length) fail('packs (duplicate id)')
  return {
    toolsVolume: { available: flag(volume.available, 'toolsVolume.available'), error: optionalText(volume.error, 'toolsVolume.error') },
    packs,
  }
}

/** One pack acknowledged by an install (POST) or uninstall (DELETE) request. */
export function readLanguagePack(value: unknown): LanguagePack {
  return readPack(value, 'pack')
}

export function readLanguagePackRuntime(value: unknown): LanguagePackRuntime {
  const body = record(value, 'runtime')
  const limits = body.limits === null ? null : record(body.limits, 'runtime.limits')
  if (!Array.isArray(body.sessions)) fail('runtime.sessions')
  return {
    status: oneOf(body.status, ['available', 'unavailable', 'stopped'] as const, 'runtime.status'),
    error: optionalText(body.error, 'runtime.error'),
    limits: limits && {
      maxSessions: count(limits.maxSessions, 'runtime.limits.maxSessions'),
      memoryBudgetBytes: count(limits.memoryBudgetBytes, 'runtime.limits.memoryBudgetBytes'),
      idleSeconds: count(limits.idleSeconds, 'runtime.limits.idleSeconds'),
    },
    sessions: body.sessions.map((item, index) => {
      const path = `runtime.sessions[${index}]`
      const s = record(item, path)
      return {
        packId: typeof s.packId === 'string' && LANGUAGE_PACK_ID_PATTERN.test(s.packId) ? s.packId : fail(`${path}.packId`),
        packVersion: name(s.packVersion, `${path}.packVersion`),
        root: oneOf(s.root, ['agent', 'worktree'] as const, `${path}.root`),
        agentId: name(s.agentId, `${path}.agentId`),
        state: oneOf(s.state, sessionStates, `${path}.state`),
        rssBytes: s.rssBytes === null ? null : count(s.rssBytes, `${path}.rssBytes`),
        startedAt: timestamp(s.startedAt, `${path}.startedAt`),
        lastUsedAt: timestamp(s.lastUsedAt, `${path}.lastUsedAt`),
        restarts: count(s.restarts, `${path}.restarts`),
        openDocuments: count(s.openDocuments, `${path}.openDocuments`),
        error: optionalText(s.error, `${path}.error`),
      }
    }),
  }
}

/** Operation status is only refreshed while the server reports work in progress. */
export function languagePacksNeedPolling(catalog: LanguagePackCatalog | null): boolean {
  return catalog !== null && catalog.packs.some(pack => pack.operation !== null)
}

/** An acknowledgement replaces its pack; the rest of the catalog is unchanged. A catalog
 * that no longer lists the pack was read from the server after the request was sent and
 * remains authoritative. */
export function withLanguagePack(catalog: LanguagePackCatalog, pack: LanguagePack): LanguagePackCatalog {
  if (!catalog.packs.some(item => item.id === pack.id)) return catalog
  return { ...catalog, packs: catalog.packs.map(item => item.id === pack.id ? pack : item) }
}

const phaseLabels: Record<LanguagePackPhase, string> = {
  queued: 'Queued', downloading: 'Downloading', verifying: 'Verifying', extracting: 'Extracting',
  publishing: 'Publishing', removing: 'Removing',
}

export type LanguagePackProgress = {
  /** Announced when it changes: operation, phase and component, without byte counts. */
  status: string
  /** Completed fraction in [0, 1], or null when the server reports no byte total. */
  fraction: number | null
  /** Byte progress, e.g. "12.0 MiB of 40.0 MiB (30%)", or null with no byte total. */
  bytes: string | null
}

export function languagePackProgress(operation: LanguagePackOperation): LanguagePackProgress {
  const action = operation.kind === 'install' ? `Installing v${operation.version}` : `Removing v${operation.version}`
  const status = `${action}: ${phaseLabels[operation.phase]}${operation.component === null ? '' : ` ${operation.component}`}`
  if (operation.bytesTotal === 0) return { status, fraction: null, bytes: null }
  const fraction = operation.bytesDone / operation.bytesTotal
  // Floor so 100% is shown only when every byte is done.
  const percent = Math.floor(fraction * 100)
  return {
    status, fraction,
    bytes: `${compactByteCount(operation.bytesDone)} of ${compactByteCount(operation.bytesTotal)} (${percent}%)`,
  }
}

export function languagePackState(pack: LanguagePack): string {
  if (pack.installed === null) return 'Not installed'
  return pack.installed.current ? `Installed v${pack.installed.version}` : `Installed v${pack.installed.version} · v${pack.version} available`
}

/** The install request's label for this pack, or null when the offered version is already installed. */
export function languagePackInstallLabel(pack: LanguagePack): string | null {
  if (pack.installed === null) return 'Install'
  return pack.installed.current ? null : `Update to v${pack.version}`
}

/** An idle grace for display: whole minutes as "90 min", anything else in seconds. */
export function idleDuration(seconds: number): string {
  return seconds % 60 === 0 ? `${(seconds / 60).toLocaleString()} min` : `${seconds.toLocaleString()} s`
}

/** How long the pack's idle language-server sessions stay warm: its own grace, else the runtime
 * default (unknown while the runtime has not reported its limits). */
export function languagePackIdleGrace(pack: LanguagePack, defaultSeconds: number | null): string {
  if (pack.idleSeconds !== null) return idleDuration(pack.idleSeconds)
  return defaultSeconds === null ? 'Runtime default' : `${idleDuration(defaultSeconds)} (runtime default)`
}

/** Abbreviated digest for display; the full value stays available to the reader. */
export function shortDigest(digest: string): string {
  return digest.slice(0, 12) + '…'
}

/** The Agent cell of a language server session: the agent's name (its ID only when the agent is not listed) and what the session serves. */
export function languagePackSessionAgent(session: Pick<LanguagePackSession, 'agentId' | 'root'>, agents: readonly { id: string; name: string }[]): string {
  const agent = agents.find(item => item.id === session.agentId)?.name ?? `Agent ${session.agentId}`
  return `${agent} · ${session.root === 'worktree' ? 'coding worktree' : 'workspace'}`
}
