import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { stripTypeScriptTypes } from 'node:module'
import test from 'node:test'
import { failureText, jsonRequest } from './appApi.ts'
import { latestRequestGuard } from './appState.ts'
import { readLanguagePack, readLanguagePackCatalog, readLanguagePackRuntime, withLanguagePack } from './languagePacks.ts'

// Execute the component's actual request/adoption code without a fake copy of
// that algorithm. This does not assert rendered browser or React lifecycle behavior.
const source = readFileSync(new URL('./LanguagePackSettings.tsx', import.meta.url), 'utf8')
const begin = source.indexOf('  async function loadCatalog('), end = source.indexOf('  useEffect(', begin)
assert.ok(begin > 0 && end > begin)
const methods = source.slice(begin, end)
const keys = ['request', 'keepingFocus', 'failureText', 'latestRequestGuard', 'jsonRequest', 'readLanguagePack', 'readLanguagePackCatalog', 'readLanguagePackRuntime',
  'withLanguagePack', 'lifetime', 'catalogGeneration', 'runtimeGeneration', 'mutationBusy',
  'setCatalog', 'setLoading', 'setLoadError', 'setPending', 'setActionError', 'setMessage', 'setRuntime', 'setRuntimeLoading', 'setRuntimeError']
const create = new Function(stripTypeScriptTypes(`function create({${keys.join(',')}}) { ${methods}\nreturn { loadCatalog, loadRuntime, change }; }`, { mode: 'strip' }) + '\nreturn create;')() as
  (env: Record<string, any>) => { loadCatalog(signal: AbortSignal, announce?: boolean): Promise<void>; loadRuntime(signal: AbortSignal): Promise<void>; change(pack: any, kind: string): Promise<void> }

type Call = { path: string; init: RequestInit; resolve(value: unknown): void; reject(error: Error): void }
function fixture() {
  const state: Record<string, any> = { catalog: null, loading: true, loadError: null, pending: null, actionError: null, message: null,
    runtime: null, runtimeLoading: true, runtimeError: null }
  const lifetime = { current: new AbortController() }
  const refs = { lifetime, catalogGeneration: { current: 0 }, runtimeGeneration: { current: 0 }, mutationBusy: { current: false } }
  const calls: Call[] = []
  // No page here to give the focus back in: the browser checks cover that.
  const keepingFocus = <Work,>(work: Work) => work
  const shared: Record<string, any> = { ...refs, keepingFocus, failureText, latestRequestGuard, jsonRequest, readLanguagePack, readLanguagePackCatalog, readLanguagePackRuntime, withLanguagePack,
    request: (path: string, init: RequestInit) => new Promise((resolve, reject) => calls.push({ path, init, resolve, reject })) }
  for (const key of Object.keys(state)) shared['set' + key[0]!.toUpperCase() + key.slice(1)] = (value: unknown) => {
    state[key] = typeof value === 'function' ? (value as (current: unknown) => unknown)(state[key]) : value
  }
  const methods = create(shared)
  return { state, refs, calls, methods, signal: lifetime.current.signal }
}
const samplePack = {
  id: 'python', language: 'Python', version: '2026.10.1', summary: '', fileTypes: ['*.py'],
  features: { diagnostics: true, navigation: true, formatter: null, linters: [] }, requires: [], downloadBytes: 0,
  components: [], defaultIgnores: [], notes: '', idleSeconds: null, installed: null, operation: null, lastError: null,
}
const pack = (change: Record<string, unknown> = {}) => ({ ...structuredClone(samplePack), ...change })
const catalog = (...packs: unknown[]) => ({ toolsVolume: { available: true, error: null }, packs: packs.length ? packs : [pack()] })
const queued = { kind: 'install', version: samplePack.version, startedAt: '2026-10-26T12:00:00Z', phase: 'queued', component: null, bytesDone: 0, bytesTotal: 0 }

test('install posts an empty JSON body and adopts the acknowledged pack', async () => {
  const f = fixture(); f.state.catalog = readLanguagePackCatalog(catalog())
  const work = f.methods.change(f.state.catalog.packs[0], 'install')
  assert.equal(f.state.pending, 'python')
  assert.equal(f.calls[0]!.path, '/api/language-packs/python/install'); assert.equal(f.calls[0]!.init.method, 'POST')
  assert.equal(f.calls[0]!.init.body, '{}')
  f.calls[0]!.resolve(pack({ operation: queued })); await work
  assert.equal(f.state.catalog.packs[0].operation.phase, 'queued')
  assert.equal(f.state.pending, null); assert.equal(f.refs.mutationBusy.current, false)
  assert.match(f.state.message, /installation accepted/); assert.equal(f.state.actionError, null)
})

test('uninstall sends DELETE to the pack resource', async () => {
  const f = fixture(); f.state.catalog = readLanguagePackCatalog(catalog(pack({ installed: { version: samplePack.version, installedAt: '2026-10-01T00:00:00Z', current: true } })))
  const work = f.methods.change(f.state.catalog.packs[0], 'uninstall')
  assert.equal(f.calls[0]!.path, '/api/language-packs/python'); assert.equal(f.calls[0]!.init.method, 'DELETE')
  f.calls[0]!.resolve(pack({ installed: f.state.catalog.packs[0].installed, operation: { ...queued, kind: 'uninstall', phase: 'removing' } })); await work
  assert.equal(f.state.catalog.packs[0].operation.kind, 'uninstall'); assert.match(f.state.message, /removal accepted/)
})

test('same-tick actions cannot send two writes', async () => {
  const f = fixture(); f.state.catalog = readLanguagePackCatalog(catalog())
  const first = f.methods.change(f.state.catalog.packs[0], 'install'); const second = f.methods.change(f.state.catalog.packs[0], 'install')
  assert.equal(f.calls.length, 1); f.calls[0]!.resolve(pack({ operation: queued })); await Promise.all([first, second])
})

test('a catalog read that began before an install settles cannot overwrite its acknowledgement', async () => {
  const f = fixture(); f.state.catalog = readLanguagePackCatalog(catalog())
  const read = f.methods.loadCatalog(f.signal)
  const write = f.methods.change(f.state.catalog.packs[0], 'install')
  f.calls[1]!.resolve(pack({ operation: queued })); await write
  f.calls[0]!.resolve(catalog()); await read
  assert.equal(f.state.catalog.packs[0].operation.phase, 'queued')
})

test('only the latest of overlapping catalog reads is adopted', async () => {
  const f = fixture()
  const older = f.methods.loadCatalog(f.signal, true), newer = f.methods.loadCatalog(f.signal)
  f.calls[1]!.resolve(catalog(pack({ operation: queued }))); await newer
  f.calls[0]!.resolve(catalog()); await older
  assert.equal(f.state.catalog.packs[0].operation.phase, 'queued'); assert.equal(f.state.loading, false)
})

test('a malformed catalog is reported and never adopted', async () => {
  const f = fixture(); const work = f.methods.loadCatalog(f.signal, true)
  f.calls[0]!.resolve({ toolsVolume: { available: true, error: null }, packs: [{ ...pack(), components: 'none' }] }); await work
  assert.equal(f.state.catalog, null); assert.match(f.state.loadError, /packs\[0\]\.components/); assert.equal(f.state.loading, false)
})

test('a rejected install shows the server reason and reloads status', async () => {
  const f = fixture(); f.state.catalog = readLanguagePackCatalog(catalog())
  const work = f.methods.change(f.state.catalog.packs[0], 'install')
  f.calls[0]!.reject(new Error('Another language pack operation is in progress.')); await work
  assert.match(f.state.actionError, /in progress\. Reloading current status\./)
  assert.equal(f.calls[1]!.path, '/api/language-packs'); assert.equal(f.state.pending, null)
  f.calls[1]!.resolve(catalog(pack({ operation: queued }))); await new Promise(resolve => setImmediate(resolve))
  assert.equal(f.state.catalog.packs[0].operation.phase, 'queued')
})

test('an acknowledgement for a different pack is not adopted', async () => {
  const f = fixture(); f.state.catalog = readLanguagePackCatalog(catalog())
  const work = f.methods.change(f.state.catalog.packs[0], 'install')
  f.calls[0]!.resolve(pack({ id: 'typescript' })); await work
  assert.equal(f.state.catalog.packs[0].operation, null); assert.match(f.state.actionError, /different language pack/)
})

test('work settling after unmount changes no state', async () => {
  const f = fixture(); f.state.catalog = readLanguagePackCatalog(catalog())
  const write = f.methods.change(f.state.catalog.packs[0], 'install'); const runtime = f.methods.loadRuntime(f.signal)
  f.refs.lifetime.current.abort()
  f.calls[0]!.reject(new Error('aborted')); f.calls[1]!.resolve({ status: 'available', error: null, limits: null, sessions: [] })
  await Promise.all([write, runtime])
  assert.equal(f.state.actionError, null); assert.equal(f.state.runtime, null); assert.equal(f.state.pending, 'python')
  assert.equal(f.calls.length, 2)
})

test('runtime failures clear stale sessions and report the error', async () => {
  const f = fixture(); f.state.runtime = { status: 'available', error: null, limits: null, sessions: [] }
  const work = f.methods.loadRuntime(f.signal); assert.equal(f.state.runtimeLoading, true)
  f.calls[0]!.resolve({ status: 'running', error: null, limits: null, sessions: [] }); await work
  assert.equal(f.state.runtime, null); assert.match(f.state.runtimeError, /runtime\.status/); assert.equal(f.state.runtimeLoading, false)
})
