import assert from 'node:assert/strict'
import test from 'node:test'
import { decodeWikiDirectory, decodeWikiLinks, decodeWikiPage, wikiLinkPath, wikiPageEndpoint, wikiLintLabel, wikiPath, wikiTopics } from './wikiNavigation.ts'
const page = (path: string, id = '12345678-1234-1234-1234-1234567890ab') => ({ id, path, title: path,
  createdAt: '2026-01-01T00:00:00Z', updatedAt: '2026-01-01T00:00:00Z' })
for (const input of ['wiki:../secrets', 'wiki:Systems/x', 'wiki:a//b', 'wiki:a?x=1', 'wiki:a#title',
  'javascript:alert(1)', 'https://example.com/wiki:x', 'wiki:/etc/passwd', 'wiki:a%2Fb', 'wiki:a\u0000'])
  test(`unsafe or unsupported internal reference is not routed: ${JSON.stringify(input)}`, () => assert.equal(wikiLinkPath(input), null))
test('canonical paths and case-insensitive schemes remain scoped and escaped', () => {
  assert.equal(wikiLinkPath('WIKI:systems/database'), 'systems/database')
  assert.equal(wikiPageEndpoint('a/b', 'wiki:systems/database'), '/api/agents/a%2Fb/memory-wiki/page?path=systems%2Fdatabase')
  assert.equal(wikiPageEndpoint('a/b', 'id?x'), '/api/agents/a%2Fb/memory-wiki/pages/id%3Fx')
  assert.equal(wikiPath('a/_b.c-d'), true)
})
test('directory is ordered by stable path, not update recency', () => {
  const result = { pages: [page('a'), page('z', '22345678-1234-1234-1234-1234567890ab')], hasMore: true, nextCursor: 'opaque' }
  assert.equal(decodeWikiDirectory(result), result)
  assert.throws(() => decodeWikiDirectory({ ...result, pages: result.pages.toReversed() }))
  assert.throws(() => decodeWikiDirectory({ ...result, pages: [page('a'), page('b', result.pages[0].id.toUpperCase())] }))
})
for (const mutation of [{ hasMore: true, nextCursor: null }, { hasMore: false, nextCursor: 'old' },
  { hasMore: true, nextCursor: 'old', pages: [] }, { pages: [page('../x')] }, { pages: [page('a', 'not-an-id')] }])
  test(`reject malformed directory ${JSON.stringify(mutation)}`, () => assert.throws(() => decodeWikiDirectory({ pages: [page('a')], hasMore: false, nextCursor: null, ...mutation })))
test('topic folders are computed without synthetic index pages or body copies', () => {
  const pages = [page('people/alex'), page('systems/database'), page('systems/database/backups')]
  const tree = wikiTopics(pages)
  assert.deepEqual(tree.children.map(item => item.name), ['people', 'systems'])
  assert.equal(tree.children[1].pages[0], pages[1])
  assert.equal(tree.children[1].children[0].path, 'systems/database')
  assert.equal(tree.children[1].children[0].pages[0], pages[2])
})
test('link inspection remains bounded and reports incompleteness without inventing empty success', () => {
  const result = { backlinks: [page('systems/a')], incomplete: true, missingTargets: ['systems/missing'], lint: [], updatedAt: '2026-01-01T00:00:00Z' }
  assert.equal(decodeWikiLinks(result), result)
  assert.throws(() => decodeWikiLinks({ ...result, backlinks: Array.from({ length: 26 }, () => page('a')) }))
  assert.throws(() => decodeWikiLinks({ ...result, missingTargets: ['../../escape'] }))
  assert.throws(() => decodeWikiLinks({ ...result, lint: [{ code: 'x', path: 'a', message: 'Advice', error: 'yes' }] }))
})

test('a wiki page response must be the page selected by id or by path', () => {
  const article = { ...page('systems/database'), markdown: '# Database' }
  assert.deepEqual(decodeWikiPage(article, article.id.toUpperCase()), article)
  assert.deepEqual(decodeWikiPage(article, 'wiki:systems/database'), article)
  assert.throws(() => decodeWikiPage(article, 'wiki:systems/other'), /Invalid Wiki page response/)
  assert.throws(() => decodeWikiPage({ ...article, id: 'not-a-uuid' }, 'not-a-uuid'), /Invalid Wiki page response/)
  assert.throws(() => decodeWikiPage({ ...article, markdown: null }, article.id), /Invalid Wiki page response/)
  assert.throws(() => decodeWikiPage({ ...article, updatedAt: 'later' }, article.id), /Invalid Wiki page response/)
})

test('a structure note addresses the reader; an unknown code keeps the server message', () => {
  assert.equal(wikiLintLabel({ code: 'wiki_timeline_shape', message: 'Most headings are dates. Prefer current knowledge by topic.' }),
    'Most headings are dates rather than subjects.')
  assert.equal(wikiLintLabel({ code: 'wiki_new_rule', message: 'Server words.' }), 'Server words.')
})
