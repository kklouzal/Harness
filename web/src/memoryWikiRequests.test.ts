import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { stripTypeScriptTypes } from 'node:module'
import test from 'node:test'
import { reconcileMemoryWikiSelection } from './memoryWikiState.ts'

const source = readFileSync(new URL('./App.tsx', import.meta.url), 'utf8')
type Kind = 'maintenance' | 'list' | 'page'
const requestTypes: Record<Kind, string> = {
  maintenance: 'void api<MemoryMaintenanceStatus>',
  list: 'void api<MemoryWikiPageSummary[]>',
  page: 'void api<MemoryWikiPage>',
}

function effect(kind: Kind) {
  const call = source.indexOf(requestTypes[kind])
  assert.ok(call >= 0, `${kind} effect request must exist`)
  const start = source.lastIndexOf('  useEffect(() => {', call)
  const end = source.indexOf('\n  }, [', call)
  assert.ok(start >= 0 && end > start, `${kind} effect boundaries must exist`)
  const body = source.slice(start + '  useEffect(() => {'.length, end)
  const identifiers = [
    'activeView', 'selectedAgentId', 'selectedWikiPageId', 'wikiQuery', 'wikiRefresh',
    'wikiListGenerationRef', 'wikiPageGenerationRef', 'api', 'reconcileMemoryWikiSelection',
    'setWikiMaintenance', 'setWikiMaintenanceUnavailable', 'setWikiLoading', 'setWikiPageLoading',
    'setWikiPages', 'setSelectedWikiPageId', 'setSelectedWikiPage', 'setWikiError',
  ]
  const js = stripTypeScriptTypes(`function effect({${identifiers.join(',')}}) {${body}\n}`, { mode: 'strip' })
  return new Function(js + '\nreturn effect;')() as (environment: Record<string, unknown>) => (() => void) | undefined
}

function fixture() {
  const calls: string[] = []
  const state: Record<string, unknown> = {
    wikiMaintenance: { marker: 'previous-status' }, wikiMaintenanceUnavailable: false,
    wikiPages: [{ id: 'previous-page' }], selectedWikiPageId: 'previous-page',
    selectedWikiPage: { id: 'previous-page', markdown: 'previous body' },
    wikiLoading: false, wikiPageLoading: false, wikiError: null,
  }
  const pending: Array<{
    path: string; signal: AbortSignal;
    resolve(value: unknown): void; reject(error: Error): void;
  }> = []
  const environment: Record<string, unknown> = {
    activeView: 'memory-wiki', selectedAgentId: 'agent-a', selectedWikiPageId: 'page-a',
    wikiQuery: '', wikiRefresh: 0,
    wikiListGenerationRef: { current: 0 }, wikiPageGenerationRef: { current: 0 },
    reconcileMemoryWikiSelection,
    api: (path: string, init: { signal: AbortSignal }) => new Promise((resolve, reject) => {
      pending.push({ path, signal: init.signal, resolve, reject })
    }),
  }
  for (const key of Object.keys(state)) {
    const setter = `set${key[0].toUpperCase()}${key.slice(1)}`
    environment[setter] = (value: unknown) => {
      calls.push(setter)
      state[key] = typeof value === 'function' ? value(state[key]) : value
    }
  }
  return { environment, pending, calls, state }
}
const flush = () => new Promise<void>((resolve) => setImmediate(resolve))

for (const kind of ['maintenance', 'list', 'page'] as const) {
  test(`${kind}: cleanup ignores a later non-AbortError failure`, async () => {
    const f = fixture()
    const cleanup = effect(kind)(f.environment)
    assert.equal(f.pending.length, 1)
    assert.equal(typeof cleanup, 'function')
    cleanup!()
    assert.equal(f.pending[0].signal.aborted, true)
    f.calls.length = 0
    f.pending[0].reject(new Error('late failure from the previous view'))
    await flush()
    assert.deepEqual(f.calls, [])
  })

  test(`${kind}: cleanup ignores a late successful result`, async () => {
    const f = fixture()
    const cleanup = effect(kind)(f.environment)
    cleanup!()
    f.calls.length = 0
    f.pending[0].resolve(kind === 'list' ? [{ id: 'stale' }] : { id: 'stale' })
    await flush()
    assert.deepEqual(f.calls, [])
  })

  test(`${kind}: a live request still reports a genuine failure`, async () => {
    const f = fixture()
    const cleanup = effect(kind)(f.environment)
    f.pending[0].reject(new Error('current request failed'))
    await flush()
    if (kind === 'maintenance') assert.equal(f.state.wikiMaintenanceUnavailable, true)
    else assert.equal(f.state.wikiError, 'current request failed')
    cleanup!()
  })
}

test('beginning a list reload invalidates an old page before React commits a new selection', async () => {
  const f = fixture()
  const pageCleanup = effect('page')(f.environment)
  const listCleanup = effect('list')(f.environment)
  assert.equal(f.pending.length, 2)
  // Intentionally do not invoke page cleanup yet. This is the interval between
  // clearing selection in the list effect and React running the next effect.
  f.calls.length = 0
  f.pending[0].resolve({ id: 'page-a', markdown: 'obsolete visible body' })
  await flush()
  assert.equal(f.state.selectedWikiPage, null)
  assert.ok(!f.calls.includes('setSelectedWikiPage'))
  f.pending[1].resolve([{ id: 'current-page', title: 'Current page', path: 'current' }])
  await flush()
  assert.equal(f.state.selectedWikiPageId, 'current-page')
  pageCleanup!(); listCleanup!()
})

test('empty/error presentation and manual refresh correspond to the bounded page request', () => {
  assert.match(source, /\[activeView, selectedAgentId, wikiQuery, wikiRefresh\]/)
  assert.match(source, /aria-label="Refresh memory wiki pages"/)
  assert.match(source, /!wikiLoading && !wikiError && wikiPages\.length === 0/)
  assert.match(source, /!wikiError && wikiPages\.length === 50/)
  assert.match(source, /new URLSearchParams\(\{ limit: '50' \}\)/)
})

test('live results preserve owner/agent route escaping and selection behavior', async () => {
  const f = fixture()
  f.environment.selectedAgentId = 'agent/with space'
  f.environment.wikiQuery = 'café & active'
  const cleanup = effect('list')(f.environment)
  const url = new URL(f.pending[0].path, 'https://example.invalid')
  assert.equal(url.pathname, '/api/agents/agent%2Fwith%20space/memory-wiki')
  assert.equal(url.searchParams.get('query'), 'café & active')
  assert.equal(url.searchParams.get('limit'), '50')
  f.pending[0].resolve([])
  await flush()
  assert.deepEqual(f.state.wikiPages, [])
  assert.equal(f.state.selectedWikiPageId, null)
  assert.equal(f.state.wikiLoading, false)
  assert.equal(f.state.wikiError, null)
  cleanup!()
})
