import assert from 'node:assert/strict'
import test from 'node:test'
import {
  DIFF_CELL_LIMIT, decodeWikiHistoryDetail, decodeWikiHistoryList, describeRestore, diffHunks, diffLines, diffRuns, restoredWikiPage, restoreFailureText, wikiHistoryPath,
  wikiHistoryRestorePath,
} from './wikiHistory.ts'

const agent = 'aaaaaaaa-0000-4000-8000-000000000001'
const entry = (overrides: Record<string, unknown> = {}) => ({
  id: 'bbbbbbbb-0000-4000-8000-000000000001', pageId: 'cccccccc-0000-4000-8000-000000000001', change: 'updated', path: 'pets', title: 'Pets',
  revision: 4, changedAt: '2026-11-15T10:00:00Z', cause: 'curation', requestIds: ['dddddddd-0000-4000-8000-000000000001'],
  maintenanceRunId: null, restoredFrom: null, withdrawnAt: null, keptUntil: '2026-12-15T10:00:00Z', bytes: 16, ...overrides,
})

test('history paths name the agent, the page and the page cursor', () => {
  assert.equal(wikiHistoryPath(agent), `/api/agents/${agent}/memory-wiki/history`)
  assert.equal(wikiHistoryPath(agent, { pageId: 'p 1', limit: 20, cursor: 'a+b=' }),
    `/api/agents/${agent}/memory-wiki/pages/p%201/history?limit=20&cursor=a%2Bb%3D`)
  assert.equal(wikiHistoryRestorePath(agent, 'h'), `/api/agents/${agent}/memory-wiki/history/h/restore`)
})

test('an article cannot offer restoration of another page from a mixed history response', () => {
  const page = entry()
  const other = entry({ id: 'bbbbbbbb-0000-4000-8000-000000000002', pageId: 'cccccccc-0000-4000-8000-000000000002' })
  const list = { entries: [page, other], nextCursor: null, retentionDays: 30, withdrawnRetentionDays: 7 }
  assert.equal(decodeWikiHistoryList(list).entries.length, 2)
  assert.equal(decodeWikiHistoryList({ ...list, entries: [page] }, page.pageId).entries.length, 1)
  assert.throws(() => decodeWikiHistoryList(list, page.pageId), /different page/)
})

test('the list and a change decode strictly', () => {
  assert.equal(decodeWikiHistoryList({ entries: [entry({ cause: 'wording' })], nextCursor: null, retentionDays: 30, withdrawnRetentionDays: 7 }).entries[0]!.cause, 'wording')
  const list = decodeWikiHistoryList({ entries: [entry(), entry({ change: 'created', revision: null, bytes: null, cause: 'unrecorded' })],
    nextCursor: null, retentionDays: 30, withdrawnRetentionDays: 7 })
  assert.equal(list.entries.length, 2)
  assert.equal(list.entries[1].revision, null)
  for (const bad of [{ cause: 'model' }, { change: 'created' }, { revision: null }, { requestIds: ['x'] }, { withdrawnAt: 'soon' }])
    assert.throws(() => decodeWikiHistoryList({ entries: [entry(bad)], nextCursor: null, retentionDays: 30, withdrawnRetentionDays: 7 }), /invalid/, JSON.stringify(bad))
  const detail = decodeWikiHistoryDetail({ entry: entry(), markdown: 'a', after: 'page', afterTitle: 'Pets', afterMarkdown: 'b', currentRevision: 9 })
  assert.equal(detail.currentRevision, 9)
  assert.equal(decodeWikiHistoryDetail({ entry: entry({ change: 'deleted' }), markdown: 'a', after: 'deleted', afterTitle: null, afterMarkdown: null,
    currentRevision: null }).after, 'deleted')
  assert.throws(() => decodeWikiHistoryDetail({ entry: entry(), markdown: 'a', after: 'page', afterTitle: null, afterMarkdown: null, currentRevision: 9 }), /invalid/)
  assert.throws(() => decodeWikiHistoryDetail({ entry: entry({ change: 'created', revision: null }), markdown: 'a', after: 'page', afterTitle: 'P',
    afterMarkdown: 'b', currentRevision: 9 }), /invalid/)
})

test('a line diff keeps unchanged lines and aligns the changed middle', () => {
  assert.deepEqual(diffLines('a\nb\nc', 'a\nx\nc'), [
    { kind: 'same', text: 'a' }, { kind: 'removed', text: 'b' }, { kind: 'added', text: 'x' }, { kind: 'same', text: 'c' }])
  assert.deepEqual(diffLines('a\nb\nc\nd', 'a\nc\nd\ne').map((line) => `${line.kind[0]}${line.text}`), ['sa', 'rb', 'sc', 'sd', 'ae'])
  assert.deepEqual(diffLines('', 'new'), [{ kind: 'removed', text: '' }, { kind: 'added', text: 'new' }])
  assert.deepEqual(diffLines('same', 'same'), [{ kind: 'same', text: 'same' }])
  // Past the bound the middle is replaced as a block rather than aligned.
  const side = Math.ceil(Math.sqrt(DIFF_CELL_LIMIT)) + 1
  const before = Array.from({ length: side }, (_, index) => `old ${index}`).join('\n')
  const after = Array.from({ length: side }, (_, index) => `new ${index}`).join('\n')
  const big = diffLines(before, after)
  assert.equal(big.length, side * 2)
  assert.equal(big[0].kind, 'removed')
  assert.equal(big[side].kind, 'added')
})

test('hunks show context around changes and count the rest', () => {
  const lines = diffLines(Array.from({ length: 20 }, (_, index) => `l${index}`).join('\n'),
    Array.from({ length: 20 }, (_, index) => index === 10 ? 'changed' : `l${index}`).join('\n'))
  const hunks = diffHunks(lines, 2)
  assert.deepEqual(hunks.map((hunk) => hunk.kind === 'skipped' ? `skip ${hunk.count}` : hunk.lines.length), ['skip 8', 6, 'skip 7'])
})

test('restore wording and refusals', () => {
  const current = decodeWikiHistoryDetail({ entry: entry(), markdown: 'a', after: 'page', afterTitle: 'Pets', afterMarkdown: 'b', currentRevision: 9 })
  assert.match(describeRestore(current), /^Restore pets to its version/)
  const withdrawn = decodeWikiHistoryDetail({ entry: entry({ change: 'deleted', withdrawnAt: '2026-11-15T11:00:00Z' }), markdown: 'a', after: 'deleted',
    afterTitle: null, afterMarkdown: null, currentRevision: null })
  assert.match(describeRestore(withdrawn), /deleted page pets.*asked to forget/)
  assert.match(restoreFailureText('revision_conflict', 'x'), /changed since/)
  assert.equal(restoreFailureText(null, 'server text'), 'server text')
})

test('Dream changes decode with their authority and reject malformed rows', async () => {
  const { decodeWikiDreamChanges, wikiDreamChangesPath, authorityLabels } = await import('./wikiHistory.ts')
  assert.equal(wikiDreamChangesPath(agent), `/api/agents/${agent}/memory-wiki/changes`)
  const change = { id: 'dddddddd-0000-4000-8000-000000000001', snippet: 'The repository moved to Forgejo.', truncated: false, authority: 'direct',
    outcome: 'updated', pagePaths: ['projects/harness'], effectiveAt: '2026-11-15T10:00:00Z', curatedAt: '2026-11-15T11:00:00Z' }
  const [decoded] = decodeWikiDreamChanges({ changes: [change] })
  assert.equal(decoded.authority, 'direct')
  assert.equal(authorityLabels.direct, 'you said it')
  assert.equal(decodeWikiDreamChanges({ changes: [{ ...change, authority: null }] })[0].authority, null)
  for (const bad of [{ ...change, outcome: 'applied' }, { ...change, authority: 'owner' }, { ...change, id: 'x' }])
    assert.throws(() => decodeWikiDreamChanges({ changes: [bad] }))
  assert.throws(() => decodeWikiDreamChanges({}))
})

test('a restore distinguishes writes and no-ops and surfaces unreadable or wrong page receipts', () => {
  const pageId = entry().pageId
  assert.equal(restoredWikiPage({ restored: true, page: { id: pageId } }, pageId), true)
  assert.equal(restoredWikiPage({ restored: false }, pageId), false)
  for (const result of [null, {}, { restored: true }, { restored: true, page: { id: agent } }])
    assert.throws(() => restoredWikiPage(result, pageId), /result was unclear/)
})

test('short lines in a large Wiki change cannot exhaust the call stack or create one span per line', () => {
  const many = 'a\n'.repeat(180000)
  const smaller = 'b\n'.repeat(40)
  const runs = diffRuns(diffLines(many, smaller))
  assert.deepEqual(runs.map(run => run.kind), ['removed', 'added', 'same'])
  assert.equal(runs[0]!.text, '− a\n'.repeat(180000).trimEnd())
  assert.equal(runs[1]!.text, '+ b\n'.repeat(40).trimEnd())
  assert.equal(runs[2]!.text, '  ')
  assert.equal(diffLines('x\n' + many, 'y\n' + many).length, 180003)
})
