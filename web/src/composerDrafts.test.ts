import assert from 'node:assert/strict'
import test from 'node:test'
import { composerDraft, setComposerDraft } from './composerDrafts.ts'

test('drafts are isolated and restored by conversation', () => {
  let drafts = setComposerDraft({}, 'conversation-a', 'exact A draft\nwith spacing  ')
  assert.equal(composerDraft(drafts, 'conversation-b'), '')
  drafts = setComposerDraft(drafts, 'conversation-b', 'B draft')
  assert.equal(composerDraft(drafts, 'conversation-a'), 'exact A draft\nwith spacing  ')
  assert.equal(composerDraft(drafts, 'conversation-b'), 'B draft')
  assert.equal(composerDraft(drafts, null), '')
})

test('clearing one draft removes its entry and leaves other conversations untouched', () => {
  const drafts = { 'conversation-a': 'A draft', 'conversation-b': 'B draft' }
  const cleared = setComposerDraft(drafts, 'conversation-a', '')
  assert.equal(composerDraft(cleared, 'conversation-a'), '')
  assert.equal(composerDraft(cleared, 'conversation-b'), 'B draft')
  // Sent/cleared drafts must not accumulate as persisted empty entries.
  assert.deepEqual(Object.keys(cleared), ['conversation-b'])
  assert.strictEqual(setComposerDraft(cleared, 'missing', ''), cleared)
  assert.strictEqual(setComposerDraft(cleared, 'conversation-b', 'B draft'), cleared)
  assert.deepEqual(drafts, { 'conversation-a': 'A draft', 'conversation-b': 'B draft' })
})

test('prototype-named ids never read or remove inherited draft properties', () => {
  const empty = {}
  assert.equal(composerDraft(empty, 'constructor'), '')
  assert.equal(composerDraft(empty, '__proto__'), '')
  assert.strictEqual(setComposerDraft(empty, 'constructor', ''), empty)
  const drafts = setComposerDraft(empty, '__proto__', 'preserved')
  assert.equal(composerDraft(drafts, '__proto__'), 'preserved')
  assert.strictEqual(Object.getPrototypeOf(drafts), Object.prototype)
  const cleared = setComposerDraft(drafts, '__proto__', '')
  assert.equal(Object.hasOwn(cleared, '__proto__'), false)
  assert.strictEqual(Object.getPrototypeOf(cleared), Object.prototype)
})
