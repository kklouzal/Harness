import assert from 'node:assert/strict'
import test from 'node:test'
import {
  browseWikiTopic,
  showNextWikiTopics,
  showPreviousWikiTopics,
  startWikiDirectoryRead,
  startWikiLinksRead,
  startWikiMaintenanceRead,
  startWikiPageRead,
} from './memoryWikiRequests.ts'

// The Memory Wiki owner's actual effect bodies, run without React: each call is
// one effect execution and returns its cleanup.
type Kind = 'maintenance' | 'list' | 'page' | 'links'
const effects = {
  maintenance: startWikiMaintenanceRead, list: startWikiDirectoryRead, page: startWikiPageRead, links: startWikiLinksRead,
}
function effect(kind: Kind) {
  return (environment: Record<string, unknown>) => effects[kind](environment as never)
}

function fixture() {
  const calls: string[] = []
  const remembered: Array<[string, string]> = []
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
    wikiQuery: '', wikiRefresh: 0, wikiAfter: null, wikiDirectoryOwner: { current: '' }, wikiDirectoryAfter: { current: null }, wikiPageRestore: { current: null }, wikiCursorHistory: { current: [] }, wikiPageNavigationPending: { current: false },
    selectedWikiPage: state.selectedWikiPage,
    wikiListGenerationRef: { current: 0 }, wikiPageGenerationRef: { current: 0 },
    agentPlacesRef: { current: {} },
    rememberWikiPage: (agentId: string, pageId: string) => { remembered.push([agentId, pageId]) },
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
  return { environment, pending, calls, state, remembered }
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

// Rendered empty/refresh/paging controls are exercised in scripts/test-app-shell.mjs.
test('each directory read requests one bounded page', () => {
  const f = fixture()
  const cleanup = effect('list')(f.environment)
  assert.equal(new URL(f.pending[0].path, 'https://example.invalid').searchParams.get('limit'), '50')
  cleanup!()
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
  const click = label === 'Next topics' ? showNextWikiTopics : showPreviousWikiTopics
  return (environment: Record<string, unknown>) => click(environment as never)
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
  browseWikiTopic({ ...f.environment, setWikiQueryInput() {}, setWikiQuery() {} } as never, 'systems')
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

test('malformed maintenance and page responses are visible read failures, never shown as data', async () => {
  const maintenance = fixture()
  const maintenanceCleanup = effect('maintenance')(maintenance.environment)
  maintenance.pending[0].resolve({ pageCount: -1 })
  await flush()
  assert.equal(maintenance.state.wikiMaintenance, null)
  assert.equal(maintenance.state.wikiMaintenanceUnavailable, true)
  maintenanceCleanup!()
  const page = fixture(); page.environment.selectedWikiPageId = validPage.id
  const pageCleanup = effect('page')(page.environment)
  page.pending[0].resolve({ ...validPage, id: '22345678-1234-1234-1234-1234567890ab', markdown: 'another page' })
  await flush()
  assert.equal(page.state.selectedWikiPage, null)
  assert.match(page.state.wikiError as string, /Invalid Wiki page response/)
  pageCleanup!()
})

// Where the Wiki was: the same listing keeps the open page; an agent change returns to that agent's.
const otherPage = { ...validPage, id: '22345678-1234-1234-1234-1234567890ab', path: 'other', title: 'Other page' }
const article = (page: typeof validPage) => ({ ...page, markdown: 'body' })
const listing = (...pages: Array<typeof validPage>) => ({ pages, hasMore: false, nextCursor: null })
function shownAgent(agentId = 'agent-a') {
  const f = fixture()
  f.environment.selectedWikiPageId = otherPage.id
  f.state.selectedWikiPageId = otherPage.id
  f.environment.wikiDirectoryOwner = { current: `${agentId}:` }
  return f
}

test('leaving the view keeps the listing, position and open page', () => {
  const f = shownAgent()
  f.environment.active = false
  f.environment.wikiAfter = 'cursor-b'
  f.state.wikiPages = [otherPage]
  assert.equal(effect('list')(f.environment), undefined)
  assert.deepEqual(f.state.wikiPages, [otherPage])
  assert.equal(f.state.selectedWikiPageId, otherPage.id)
  assert.equal(f.state.wikiAfter, null, 'the fixture cursor state is untouched')
  assert.equal(f.pending.length, 0)
  assert.equal(f.state.wikiLoading, false)
})

test('re-reading the same directory page keeps the selection and the in-flight article read', async () => {
  const f = shownAgent()
  f.state.wikiPages = [otherPage]
  const generation = f.environment.wikiPageGenerationRef as { current: number }
  const before = generation.current
  const cleanup = effect('list')(f.environment)
  assert.equal(generation.current, before, 'an article read in flight stays current')
  assert.deepEqual(f.state.wikiPages, [otherPage], 'the listing stays shown while it refreshes')
  assert.equal(f.state.selectedWikiPageId, otherPage.id)
  f.pending[0].resolve(listing(validPage, otherPage))
  await flush()
  assert.equal(f.state.selectedWikiPageId, otherPage.id)
  assert.equal(f.state.wikiLoading, false)
  cleanup!()
})

test('a re-read keeps a page the listing does not hold (a link target), and clears only when the Wiki is empty', async () => {
  const unlisted = shownAgent()
  const cleanup = effect('list')(unlisted.environment)
  unlisted.pending[0].resolve(listing(validPage))
  await flush()
  assert.equal(unlisted.state.selectedWikiPageId, otherPage.id)
  cleanup!()
  const empty = shownAgent()
  const cleanupEmpty = effect('list')(empty.environment)
  empty.pending[0].resolve(listing())
  await flush()
  assert.equal(empty.state.selectedWikiPageId, null)
  cleanupEmpty!()
})

test('a failed re-read leaves what is shown beside the error', async () => {
  const f = shownAgent()
  f.state.wikiPages = [otherPage]
  const cleanup = effect('list')(f.environment)
  f.pending[0].reject(new Error('Controlled failure'))
  await flush()
  assert.deepEqual(f.state.wikiPages, [otherPage])
  assert.equal(f.state.selectedWikiPageId, otherPage.id)
  assert.equal(f.state.wikiError, 'Controlled failure')
  cleanup!()
})

test('a failed re-read keeps Next usable for the listing still shown', async () => {
  const f = shownAgent()
  f.state.wikiNext = 'cursor-b'
  const cleanup = effect('list')(f.environment)
  assert.equal(f.state.wikiNext, 'cursor-b')
  f.pending[0].reject(new Error('Controlled failure'))
  await flush()
  assert.equal(f.state.wikiNext, 'cursor-b')
  assert.equal((f.environment.wikiPageNavigationPending as { current: boolean }).current, false)
  cleanup!()
})

test('a changed directory cursor opens that page of the listing', async () => {
  const f = shownAgent()
  f.environment.wikiAfter = 'cursor-b'
  const cleanup = effect('list')(f.environment)
  assert.equal(f.state.selectedWikiPageId, null)
  f.pending[0].resolve(listing(validPage, otherPage))
  await flush()
  assert.equal(f.state.selectedWikiPageId, validPage.id)
  cleanup!()
})

test('an agent change reopens that agent\'s remembered page while it is listed, else the first', async () => {
  for (const [listed, expected] of [[[validPage, otherPage], otherPage.id], [[validPage], validPage.id]] as const) {
    const f = fixture()
    f.environment.wikiDirectoryOwner = { current: 'agent-b:' }
    f.environment.agentPlacesRef = { current: { 'agent-a': { wikiPage: otherPage.id } } }
    const cleanup = effect('list')(f.environment)
    f.pending[0].resolve(listing(...listed))
    await flush()
    assert.equal(f.state.selectedWikiPageId, expected)
    assert.equal((f.environment.wikiPageRestore as { current: string | null }).current, null)
    cleanup!()
  }
})

test('the remembered page survives an agent\'s first read being superseded', async () => {
  const f = fixture()
  f.environment.wikiDirectoryOwner = { current: 'agent-b:old search' }
  f.environment.wikiQuery = 'old search'
  f.environment.agentPlacesRef = { current: { 'agent-a': { wikiPage: otherPage.id } } }
  effect('list')(f.environment)!()
  f.environment.wikiQuery = ''
  const cleanup = effect('list')(f.environment)
  f.pending[1].resolve(listing(validPage, otherPage))
  await flush()
  assert.equal(f.state.selectedWikiPageId, otherPage.id)
  cleanup!()
})

test('a search on the same agent opens its first result, not the remembered page', async () => {
  const f = fixture()
  f.environment.wikiDirectoryOwner = { current: 'agent-a:' }
  f.environment.wikiQuery = 'search'
  f.environment.agentPlacesRef = { current: { 'agent-a': { wikiPage: otherPage.id } } }
  const cleanup = effect('list')(f.environment)
  f.pending[0].resolve(listing(validPage, otherPage))
  await flush()
  assert.equal(f.state.selectedWikiPageId, validPage.id)
  cleanup!()
})

test('only a current article read is remembered, under the agent that read it and by its real id', async () => {
  const f = fixture()
  f.environment.selectedWikiPageId = 'wiki:other'
  const cleanup = effect('page')(f.environment)
  f.pending[0].resolve(article(otherPage))
  await flush()
  assert.deepEqual(f.remembered, [['agent-a', otherPage.id]])
  cleanup!()
  const late = fixture()
  late.environment.selectedWikiPageId = otherPage.id
  const lateCleanup = effect('page')(late.environment)
  lateCleanup!()
  late.environment.selectedAgentId = 'agent-b'
  late.pending[0].resolve(article(otherPage))
  await flush()
  assert.deepEqual(late.remembered, [], 'a superseded read records nothing')
})

test('clearing the selection during an article read ends its loading state', async () => {
  const f = fixture()
  f.environment.selectedWikiPageId = otherPage.id
  const cleanup = effect('page')(f.environment)
  assert.equal(f.state.wikiPageLoading, true)
  cleanup!()
  f.environment.selectedWikiPageId = null
  assert.equal(effect('page')(f.environment), undefined)
  assert.equal(f.state.wikiPageLoading, false)
  f.pending[0].resolve(article(otherPage))
  await flush()
  assert.equal(f.state.selectedWikiPage, null)
})
