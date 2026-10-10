import { decodeWikiDirectory, decodeWikiLinks, wikiPageEndpoint } from './wikiNavigation.ts'
import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { stripTypeScriptTypes } from 'node:module'
import test from 'node:test'
import { reconcileMemoryWikiSelection } from './memoryWikiState.ts'

// The request effects live in the always-mounted owner; the paging/breadcrumb
// handlers in its lazily loaded view.
const source = process.env.HARNESS_WIKI_REQUEST_TEST_SOURCE
  ? readFileSync(process.env.HARNESS_WIKI_REQUEST_TEST_SOURCE, 'utf8')
  : ['./MemoryWikiWorkspace.tsx', './MemoryWikiPanel.tsx'].map((file) => readFileSync(new URL(file, import.meta.url), 'utf8')).join('\n')
type Kind = 'maintenance' | 'list' | 'page' | 'links'
const requestTypes: Record<Kind, string> = {
  maintenance: 'void api<MemoryMaintenanceStatus>',
  list: 'void api<WikiDirectoryPage>',
  page: 'void api<MemoryWikiPage>',
  links: 'void api<WikiLinks>',
}

function effect(kind: Kind) {
  const call = source.indexOf(requestTypes[kind])
  assert.ok(call >= 0, `${kind} effect request must exist`)
  const start = source.lastIndexOf('  useEffect(() => {', call)
  const end = source.indexOf('\n  }, [', call)
  assert.ok(start >= 0 && end > start, `${kind} effect boundaries must exist`)
  const body = source.slice(start + '  useEffect(() => {'.length, end)
  const identifiers = [
    'active', 'selectedAgentId', 'selectedWikiPageId', 'selectedWikiPage', 'wikiQuery', 'wikiRefresh',
    'decodeWikiLinks', 'setWikiLinks',
    'wikiAfter', 'wikiDirectoryOwner', 'wikiCursorHistory', 'wikiPageNavigationPending', 'decodeWikiDirectory', 'wikiPageEndpoint', 'setWikiAfter', 'setWikiNext',
    'wikiListGenerationRef', 'wikiPageGenerationRef', 'api', 'reconcileMemoryWikiSelection',
    'initialWorkspaceNavigationRef',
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
    selectedWikiPage: { id: 'previous-page', markdown: 'previous body', updatedAt: '2026-01-01T00:00:00Z' },
    wikiLinks: { marker: 'previous inspection' },
    wikiLoading: false, wikiPageLoading: false, wikiError: null, wikiAfter: null, wikiNext: null,
  }
  const pending: Array<{
    path: string; signal: AbortSignal;
    resolve(value: unknown): void; reject(error: Error): void;
  }> = []
  const environment: Record<string, unknown> = {
    active: true, selectedAgentId: 'agent-a', selectedWikiPageId: 'page-a',
    wikiQuery: '', wikiRefresh: 0, wikiAfter: null, wikiDirectoryOwner: { current: '' }, wikiCursorHistory: { current: [] }, wikiPageNavigationPending: { current: false },
    decodeWikiDirectory, decodeWikiLinks, wikiPageEndpoint, selectedWikiPage: state.selectedWikiPage,
    wikiListGenerationRef: { current: 0 }, wikiPageGenerationRef: { current: 0 },
    initialWorkspaceNavigationRef: { current: null },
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
const validPage = { id: '12345678-1234-1234-1234-1234567890ab', title: 'Current page', path: 'current',
  createdAt: '2026-01-01T00:00:00Z', updatedAt: '2026-01-01T00:00:00Z' }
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
  f.pending[1].resolve({ pages: [validPage], hasMore: false, nextCursor: null })
  await flush()
  assert.equal(f.state.selectedWikiPageId, validPage.id)
  pageCleanup!(); listCleanup!()
})

test('empty/error presentation and manual refresh correspond to the bounded page request', () => {
  assert.match(source, /\[active, selectedAgentId, wikiQuery, wikiRefresh, wikiAfter\]/)
  assert.match(source, /aria-label="Refresh memory wiki pages"/)
  assert.match(source, /!wikiLoading && !wikiError && wikiPages\.length === 0/)
  assert.match(source, /Next topics/); assert.match(source, /No more matching pages at this cursor/)
  assert.match(source, /new URLSearchParams\(\{ limit: '50' \}\)/)
})

test('live results preserve owner/agent route escaping and selection behavior', async () => {
  const f = fixture()
  f.environment.selectedAgentId = 'agent/with space'
  f.environment.wikiQuery = 'café & active'
  const cleanup = effect('list')(f.environment)
  const url = new URL(f.pending[0].path, 'https://example.invalid')
  assert.equal(url.pathname, '/api/agents/agent%2Fwith%20space/memory-wiki/directory')
  assert.equal(url.searchParams.get('query'), 'café & active')
  assert.equal(url.searchParams.get('limit'), '50')
  f.pending[0].resolve({ pages: [], hasMore: false, nextCursor: null })
  await flush()
  assert.deepEqual(f.state.wikiPages, [])
  assert.equal(f.state.selectedWikiPageId, null)
  assert.equal(f.state.wikiLoading, false)
  assert.equal(f.state.wikiError, null)
  cleanup!()
})


test('a changed agent or query never transmits another namespace cursor', async () => {
  const f = fixture(); f.environment.wikiAfter = 'cursor-from-old-query'
  f.environment.wikiDirectoryOwner = { current: 'other-agent:old-query' }
  const cleanup = effect('list')(f.environment)
  assert.equal(new URL(f.pending[0].path, 'https://example.invalid').searchParams.has('after'), false)
  assert.equal(f.state.wikiAfter, null)
  cleanup!(); f.pending[0].resolve({ pages: [], hasMore: false, nextCursor: null }); await flush()
})

test('matching scope cursor is forwarded and the returned next cursor is adopted only while current', async () => {
  const f = fixture(); f.environment.wikiAfter = 'first-cursor'; f.environment.wikiDirectoryOwner = { current: 'agent-a:' }
  const cleanup = effect('list')(f.environment)
  assert.equal(new URL(f.pending[0].path, 'https://example.invalid').searchParams.get('after'), 'first-cursor')
  f.pending[0].resolve({ pages: [validPage], hasMore: true, nextCursor: 'next-cursor' }); await flush()
  assert.equal(f.state.wikiNext, 'next-cursor'); assert.equal(f.state.wikiError, null); cleanup!()
})

test('malformed directory data is a read failure, not an empty Wiki', async () => {
  const f = fixture(); const cleanup = effect('list')(f.environment)
  f.pending[0].resolve({ pages: [], hasMore: true, nextCursor: 'invalid' }); await flush()
  assert.match(f.state.wikiError as string, /Invalid Wiki/); assert.equal(f.state.wikiNext, null); cleanup!()
})

test('internal link navigation uses the owned path endpoint and leaves the ordinary page route intact', async () => {
  const f = fixture(); f.environment.selectedWikiPageId = 'wiki:systems/database'
  const cleanup = effect('page')(f.environment)
  assert.equal(f.pending[0].path, '/api/agents/agent-a/memory-wiki/page?path=systems%2Fdatabase')
  cleanup!(); f.pending[0].reject(new Error('late link')); await flush(); assert.equal(f.state.wikiError, null)
})

function navigation(label: 'Next topics' | 'Previous topics') {
  const end = source.indexOf(`}>${label}</button>`)
  const start = source.lastIndexOf('onClick={() => ', end)
  assert.ok(start >= 0 && end > start)
  const body = source.slice(start + 'onClick={() => '.length, end)
  return new Function('environment', `const {wikiNext, wikiAfter, wikiCursorHistory, wikiPageNavigationPending, setWikiLoading, setWikiAfter, setWikiNext} = environment; ${body}`) as (environment: Record<string, unknown>) => void
}

test('repeated next clicks before React renders cannot push a duplicate cursor', () => {
  const f = fixture(); f.environment.wikiNext = 'next'; f.environment.wikiPageNavigationPending = { current: false }
  navigation('Next topics')(f.environment); navigation('Next topics')(f.environment)
  assert.deepEqual((f.environment.wikiCursorHistory as {current: unknown[]}).current, [null])
  assert.equal(f.state.wikiAfter, 'next'); assert.equal(f.state.wikiLoading, true)
})

test('repeated previous clicks before React renders cannot discard two cursor steps', () => {
  const f = fixture(); f.environment.wikiCursorHistory = { current: [null, 'earlier'] }
  navigation('Previous topics')(f.environment); navigation('Previous topics')(f.environment)
  assert.deepEqual((f.environment.wikiCursorHistory as {current: unknown[]}).current, [null])
  assert.equal(f.state.wikiAfter, 'earlier')
})


const linkResult = { backlinks: [], missingTargets: [], lint: [], incomplete: false, updatedAt: '2026-01-01T00:00:00Z' }

for (const next of ['page', 'list'] as const) {
  test(`a ${next} load invalidates old link inspection before React runs the old cleanup`, async () => {
    const f = fixture()
    const oldCleanup = effect('links')(f.environment)
    const newCleanup = effect(next)(f.environment)
    f.calls.length = 0
    f.pending[0].resolve(linkResult)
    await flush()
    assert.equal(f.state.wikiLinks, null)
    assert.ok(!f.calls.includes('setWikiLinks'))
    oldCleanup!(); newCleanup!()
    f.pending[1].reject(new Error('cancelled current request')); await flush()
  })

  test(`beginning a ${next} load clears older inspection immediately`, async () => {
    const f = fixture()
    const cleanup = effect(next)(f.environment)
    assert.equal(f.state.wikiLinks, null)
    cleanup!(); f.pending[0].reject(new Error('late failure')); await flush()
  })
}

test('current matching-version link inspection is accepted without changing article selection', async () => {
  const f = fixture(); const selected = f.state.selectedWikiPage
  const cleanup = effect('links')(f.environment)
  f.pending[0].resolve(linkResult); await flush()
  assert.equal(f.state.wikiLinks, linkResult)
  assert.equal(f.state.selectedWikiPage, selected)
  cleanup!()
})

test('different page-version inspection is not attached to the displayed article', async () => {
  const f = fixture(); const cleanup = effect('links')(f.environment)
  f.pending[0].resolve({ ...linkResult, updatedAt: '2026-01-02T00:00:00Z' }); await flush()
  assert.equal(f.state.wikiLinks, null)
  cleanup!()
})

test('link inspection cleanup ignores a late success even if its page version still matches', async () => {
  const f = fixture(); const cleanup = effect('links')(f.environment)
  cleanup!(); f.calls.length = 0
  f.pending[0].resolve(linkResult); await flush()
  assert.deepEqual(f.calls, [])
})

test('failed or malformed link inspection does not remove a usable article', async () => {
  for (const fail of [false, true]) {
    const f = fixture(); const selected = f.state.selectedWikiPage
    const cleanup = effect('links')(f.environment)
    if (fail) f.pending[0].reject(new Error('inspection unavailable'))
    else f.pending[0].resolve({ ...linkResult, backlinks: 'malformed' })
    await flush()
    assert.equal(f.state.selectedWikiPage, selected)
    assert.equal(f.state.wikiLinks, null)
    assert.equal(f.state.wikiError, null)
    cleanup!()
  }
})

test('revisiting the current topic from a later directory page clears obsolete Previous cursors', () => {
  const f = fixture()
  f.environment.wikiCursorHistory = { current: [null] }
  f.state.wikiAfter = 'later-page'
  const marker = source.indexOf('className="wiki-breadcrumbs"')
  const start = source.indexOf('onClick={() => {', marker)
  const end = source.indexOf('}}>{segment}', start)
  assert.ok(marker >= 0 && start > marker && end > start)
  const body = source.slice(start + 'onClick={() => {'.length, end)
  const onClick = new Function('environment', `const {parts, index, wikiCursorHistory, setWikiQueryInput, setWikiQuery, setWikiAfter, setWikiNext} = environment; ${body}`)
  onClick({ ...f.environment, parts: ['systems', 'database'], index: 0,
    setWikiQueryInput() {}, setWikiQuery() {} })
  assert.equal(f.state.wikiAfter, null)
  assert.deepEqual((f.environment.wikiCursorHistory as {current: unknown[]}).current, [])
  // An obsolete null cursor previously set loading without changing wikiAfter,
  // leaving no dependency change to start a request and release the spinner.
  navigation('Previous topics')(f.environment)
  assert.equal(f.state.wikiLoading, false)
})

test('a repeated directory cursor is rejected before Next can enter a requestless loading state', async () => {
  const f = fixture()
  f.environment.wikiAfter = 'current-cursor'
  f.environment.wikiDirectoryOwner = { current: 'agent-a:' }
  const cleanup = effect('list')(f.environment)
  f.pending[0].resolve({ pages: [validPage], hasMore: true, nextCursor: 'current-cursor' })
  await flush()
  assert.match(f.state.wikiError as string, /pagination did not advance/)
  assert.equal(f.state.wikiNext, null)
  assert.equal(f.state.wikiLoading, false)
  cleanup!()
})
