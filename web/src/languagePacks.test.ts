import assert from 'node:assert/strict'
import test from 'node:test'
import {
  idleDuration,
  languagePackIdleGrace,
  languagePackInstallLabel,
  languagePackProgress,
  languagePackSessionAgent,
  languagePacksNeedPolling,
  languagePackState,
  readLanguagePack,
  readLanguagePackCatalog,
  readLanguagePackRuntime,
  shortDigest,
  withLanguagePack,
  type LanguagePackCatalog,
  type LanguagePackOperation,
} from './languagePacks.ts'

const digest = 'ab'.repeat(32)
const samplePack = {
  id: 'python',
  language: 'Python',
  version: '2026.10.1',
  summary: 'Pyright diagnostics and navigation with Ruff formatting.',
  fileTypes: ['*.py', '*.pyi'],
  features: { diagnostics: true, navigation: true, formatter: 'ruff', linters: ['ruff'] },
  requires: [{ name: 'node', path: '/usr/bin/node' }],
  downloadBytes: 41_943_040,
  components: [{
    id: 'pyright', name: 'Pyright', version: '1.1.400', licence: 'MIT',
    licenceUrl: 'https://github.com/microsoft/pyright/blob/main/LICENSE.txt',
    sourceUrl: 'https://github.com/microsoft/pyright', bytes: 20_971_520, sha256: digest,
  }],
  defaultIgnores: ['.venv/**', '__pycache__/**'],
  notes: 'Uses the interpreter found on PATH.',
  idleSeconds: null as null | number,
  installed: null as null | { version: string; installedAt: string; current: boolean },
  operation: null as null | Record<string, unknown>,
  lastError: null as null | { message: string; at: string },
}
const pack = () => structuredClone(samplePack)
const catalog = (packs: unknown[] = [pack()]) => ({ toolsVolume: { available: true, error: null }, packs })
const operation = (change: Partial<LanguagePackOperation> = {}): LanguagePackOperation => ({
  kind: 'install', version: '2026.10.1', startedAt: '2026-10-26T12:00:00Z', phase: 'downloading',
  component: 'Pyright', bytesDone: 12_582_912, bytesTotal: 41_943_040, ...change,
})

test('a complete catalog is decoded field for field', () => {
  const installed = pack(); installed.id = 'c-cpp'; installed.language = 'C/C++'
  installed.installed = { version: '2026.9.0', installedAt: '2026-10-01T08:00:00Z', current: false }
  installed.operation = operation()
  installed.lastError = { message: 'Checksum mismatch for clangd.', at: '2026-10-20T10:00:00Z' }
  installed.features.formatter = null; installed.requires = []; installed.idleSeconds = 5_400
  const value = { ...catalog([pack(), installed]), toolsVolume: { available: false, error: 'Volume not mounted.' } }
  assert.deepEqual(readLanguagePackCatalog(value), value)
})

test('unknown additive fields are not carried into rendered state', () => {
  const extra = { ...pack(), future: 'x', components: [{ ...samplePack.components[0], future: 1 }] }
  const decoded = readLanguagePackCatalog({ ...catalog([extra]), future: true })
  assert.deepEqual(decoded, catalog([pack()]))
})

for (const bad of [null, [], {}, { toolsVolume: {}, packs: [] }, { toolsVolume: { available: true, error: null } },
  { toolsVolume: { available: true, error: null }, packs: {} }]) {
  test(`reject an incomplete catalog ${JSON.stringify(bad)}`, () => assert.throws(() => readLanguagePackCatalog(bad), /Invalid language pack response/))
}

for (const [label, mutate] of [
  ['id with path syntax', (p: any) => { p.id = '../python' }],
  ['uppercase id', (p: any) => { p.id = 'Python' }],
  ['blank language', (p: any) => { p.language = ' ' }],
  ['missing version', (p: any) => { delete p.version }],
  ['non-string file type', (p: any) => { p.fileTypes = ['*.py', 3] }],
  ['diagnostics flag as text', (p: any) => { p.features.diagnostics = 'true' }],
  ['linters missing', (p: any) => { delete p.features.linters }],
  ['requirement without path', (p: any) => { p.requires = [{ name: 'node' }] }],
  ['negative download size', (p: any) => { p.downloadBytes = -1 }],
  ['fractional download size', (p: any) => { p.downloadBytes = 1.5 }],
  ['short digest', (p: any) => { p.components[0].sha256 = 'abc123' }],
  ['script licence link', (p: any) => { p.components[0].licenceUrl = 'javascript:alert(1)' }],
  ['relative source link', (p: any) => { p.components[0].sourceUrl = '/pyright' }],
  ['installed without time', (p: any) => { p.installed = { version: '1', current: true } }],
  ['installed time not a date', (p: any) => { p.installed = { version: '1', installedAt: 'yesterday', current: true } }],
  ['unknown operation phase', (p: any) => { p.operation = { ...operation(), phase: 'compiling' } }],
  ['unknown operation kind', (p: any) => { p.operation = { ...operation(), kind: 'upgrade' } }],
  ['progress beyond total', (p: any) => { p.operation = { ...operation(), bytesDone: 2, bytesTotal: 1 } }],
  ['error without message', (p: any) => { p.lastError = { at: '2026-10-20T10:00:00Z' } }],
  ['notes missing', (p: any) => { delete p.notes }],
  ['idle grace missing', (p: any) => { delete p.idleSeconds }],
  ['zero idle grace', (p: any) => { p.idleSeconds = 0 }],
  ['idle grace as text', (p: any) => { p.idleSeconds = '5400' }],
] as const) {
  test(`reject a malformed pack: ${label}`, () => {
    const value = pack(); mutate(value)
    assert.throws(() => readLanguagePackCatalog(catalog([value])), /Invalid language pack response: packs\[0\]/)
    assert.throws(() => readLanguagePack(value), /Invalid language pack response: pack/)
  })
}

test('one malformed pack rejects the whole catalog rather than rendering the rest', () => {
  const broken = pack(); broken.id = 'typescript'; (broken as any).downloadBytes = '12'
  assert.throws(() => readLanguagePackCatalog(catalog([pack(), broken])), /packs\[1\]\.downloadBytes/)
})

test('duplicate pack ids are rejected', () => {
  assert.throws(() => readLanguagePackCatalog(catalog([pack(), pack()])), /duplicate id/)
})

test('tools volume availability must be explicit', () => {
  assert.throws(() => readLanguagePackCatalog({ ...catalog(), toolsVolume: { available: 'no', error: null } }), /toolsVolume\.available/)
  assert.throws(() => readLanguagePackCatalog({ ...catalog(), toolsVolume: { available: false, error: 5 } }), /toolsVolume\.error/)
})

const runtime = {
  status: 'available', error: null,
  limits: { maxSessions: 4, memoryBudgetBytes: 2_147_483_648, idleSeconds: 600 },
  sessions: [{ packId: 'python', packVersion: '2026.10.1', root: 'worktree', agentId: 'agent-1', state: 'ready', rssBytes: 104_857_600,
    startedAt: '2026-10-26T12:00:00Z', lastUsedAt: '2026-10-26T12:05:00Z', restarts: 0, openDocuments: 3, error: null }],
}

test('runtime status decodes available and unavailable reports', () => {
  assert.deepEqual(readLanguagePackRuntime(runtime), runtime)
  const unavailable = { status: 'unavailable', error: 'The execution service is not reachable.', limits: null, sessions: [] }
  assert.deepEqual(readLanguagePackRuntime(unavailable), unavailable)
  const stopped = { status: 'stopped', error: null, limits: null, sessions: [] }
  assert.deepEqual(readLanguagePackRuntime(stopped), stopped)
  const unknownMemory = structuredClone(runtime); unknownMemory.sessions[0]!.rssBytes = null as never
  assert.equal(readLanguagePackRuntime(unknownMemory).sessions[0]!.rssBytes, null)
})

for (const [label, mutate] of [
  ['unknown status', (r: any) => { r.status = 'degraded' }],
  ['sessions missing', (r: any) => { delete r.sessions }],
  ['limits partially present', (r: any) => { delete r.limits.idleSeconds }],
  ['unknown session state', (r: any) => { r.sessions[0].state = 'sleeping' }],
  ['negative restarts', (r: any) => { r.sessions[0].restarts = -1 }],
  ['last used not a date', (r: any) => { r.sessions[0].lastUsedAt = 'later' }],
  ['memory as text', (r: any) => { r.sessions[0].rssBytes = '100' }],
] as const) {
  test(`reject malformed runtime status: ${label}`, () => {
    const value = structuredClone(runtime); mutate(value)
    assert.throws(() => readLanguagePackRuntime(value), /Invalid language pack response: runtime/)
  })
}

test('each pack shows its own idle grace, or the runtime default for packs without one', () => {
  const go = pack(); go.idleSeconds = 5_400
  assert.equal(languagePackIdleGrace(go, 3_600), '90 min')
  assert.equal(languagePackIdleGrace(go, null), '90 min')
  assert.equal(languagePackIdleGrace(pack(), 3_600), '60 min (runtime default)')
  assert.equal(languagePackIdleGrace(pack(), null), 'Runtime default')
  assert.equal(idleDuration(90), '90 s')
})

test('polling is needed only while some pack reports an operation', () => {
  const idle = readLanguagePackCatalog(catalog([pack()]))
  assert.equal(languagePacksNeedPolling(null), false)
  assert.equal(languagePacksNeedPolling(idle), false)
  assert.equal(languagePacksNeedPolling({ ...idle, packs: [] }), false)
  const busy = pack(); busy.id = 'typescript'; busy.operation = operation({ kind: 'uninstall', phase: 'removing', component: null, bytesDone: 0, bytesTotal: 0 })
  assert.equal(languagePacksNeedPolling(readLanguagePackCatalog(catalog([pack(), busy]))), true)
})

test('progress reports phase, component and floored byte percentage', () => {
  assert.deepEqual(languagePackProgress(operation()), {
    status: 'Installing v2026.10.1: Downloading Pyright', fraction: 0.3, bytes: '12.0 MiB of 40.0 MiB (30%)',
  })
  assert.equal(languagePackProgress(operation({ bytesDone: 41_943_039 })).bytes, '40.0 MiB of 40.0 MiB (99%)')
  assert.equal(languagePackProgress(operation({ bytesDone: 41_943_040 })).bytes, '40.0 MiB of 40.0 MiB (100%)')
  assert.equal(languagePackProgress(operation({ phase: 'queued', component: null, bytesDone: 0 })).status, 'Installing v2026.10.1: Queued')
})

test('an operation without a byte total is indeterminate, not zero percent', () => {
  assert.deepEqual(languagePackProgress(operation({ kind: 'uninstall', phase: 'removing', component: null, bytesDone: 0, bytesTotal: 0 })), {
    status: 'Removing v2026.10.1: Removing', fraction: null, bytes: null,
  })
})

test('state and install action follow the installed version', () => {
  const value = readLanguagePack(pack())
  assert.equal(languagePackState(value), 'Not installed'); assert.equal(languagePackInstallLabel(value), 'Install')
  value.installed = { version: '2026.10.1', installedAt: '2026-10-01T08:00:00Z', current: true }
  assert.equal(languagePackState(value), 'Installed v2026.10.1'); assert.equal(languagePackInstallLabel(value), null)
  value.installed = { version: '2026.9.0', installedAt: '2026-10-01T08:00:00Z', current: false }
  assert.equal(languagePackState(value), 'Installed v2026.9.0 · v2026.10.1 available')
  assert.equal(languagePackInstallLabel(value), 'Update to v2026.10.1')
})

test('an acknowledged pack replaces only its own catalog entry', () => {
  const other = pack(); other.id = 'typescript'; other.language = 'TypeScript'
  const before: LanguagePackCatalog = readLanguagePackCatalog(catalog([pack(), other]))
  const acknowledged = readLanguagePack({ ...pack(), operation: operation({ phase: 'queued', component: null, bytesDone: 0 }) })
  const after = withLanguagePack(before, acknowledged)
  assert.equal(after.packs[0], acknowledged); assert.equal(after.packs[1], before.packs[1]); assert.equal(after.toolsVolume, before.toolsVolume)
  const unlisted = readLanguagePack({ ...pack(), id: 'rust' })
  assert.equal(withLanguagePack(before, unlisted), before)
})

test('digests are abbreviated for display only', () => {
  assert.equal(shortDigest(digest), 'abababababab…')
})

test('a session names its agent and what it serves, never a bare ID for a listed agent', () => {
  const agents = [{ id: 'agent-1', name: 'Coder' }]
  assert.equal(languagePackSessionAgent({ agentId: 'agent-1', root: 'worktree' }, agents), 'Coder · coding worktree')
  assert.equal(languagePackSessionAgent({ agentId: 'agent-1', root: 'agent' }, agents), 'Coder · workspace')
  assert.equal(languagePackSessionAgent({ agentId: 'agent-9', root: 'agent' }, agents), 'Agent agent-9 · workspace')
  assert.throws(() => readLanguagePackRuntime({ ...runtime, sessions: [{ ...runtime.sessions[0], root: 'project' }] }), /sessions\[0\]\.root/)
})

test('a published pack whose install was not recorded is still installed (and so removable)', () => {
  const published = { ...catalog().packs[0], installed: { version: '2026.10.1', installedAt: null, current: true } }
  assert.deepEqual(readLanguagePack(published).installed, { version: '2026.10.1', installedAt: null, current: true })
  assert.throws(() => readLanguagePack({ ...published, installed: { version: '2026.10.1', installedAt: 'soon', current: true } }), /installedAt/)
})
