import assert from 'node:assert/strict'
import test from 'node:test'
import { readAgentPlaces, rememberWikiPage, retainAgentPlaces } from './agentPlaces.ts'

test('each agent keeps its Wiki page, and an unchanged one keeps the identity', () => {
  const one = rememberWikiPage({}, 'a', 'p1')
  const two = rememberWikiPage(one, 'b', 'p2')
  assert.deepEqual(two, { a: { wikiPage: 'p1' }, b: { wikiPage: 'p2' } })
  assert.deepEqual(rememberWikiPage(two, 'a', 'p3'), { a: { wikiPage: 'p3' }, b: { wikiPage: 'p2' } })
  assert.equal(rememberWikiPage(two, 'a', 'p1'), two)
})

test('deleted agents lose their places; an unchanged directory keeps the identity', () => {
  const places = { a: { wikiPage: 'p1' }, b: { wikiPage: 'p2' } }
  assert.equal(retainAgentPlaces(places, ['a', 'b', 'c']), places)
  assert.deepEqual(retainAgentPlaces(places, ['b']), { b: { wikiPage: 'p2' } })
})

test('stored places keep every valid page; malformed ones and the conversations older versions stored are ignored', () => {
  for (const malformed of [null, 7, 'text', [], undefined]) assert.deepEqual(readAgentPlaces(malformed), {})
  assert.deepEqual(readAgentPlaces({
    a: { conversation: 'c1', coding: 'k1', wikiPage: 'p1' }, b: { conversation: 'c2' }, c: { wikiPage: 3 }, d: 'text', e: [], f: null, g: { wikiPage: '' },
  }), { a: { wikiPage: 'p1' } })
})
