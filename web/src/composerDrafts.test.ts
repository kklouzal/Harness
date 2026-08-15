import assert from 'node:assert/strict'
import test from 'node:test'
import { composerDraft, removeComposerDraft, setComposerDraft } from './composerDrafts.ts'

test('drafts are isolated and restored by conversation', () => {
  let drafts = setComposerDraft({}, 'conversation-a', 'exact A draft\nwith spacing  ')
  assert.equal(composerDraft(drafts, 'conversation-b'), '')
  drafts = setComposerDraft(drafts, 'conversation-b', 'B draft')
  assert.equal(composerDraft(drafts, 'conversation-a'), 'exact A draft\nwith spacing  ')
  assert.equal(composerDraft(drafts, 'conversation-b'), 'B draft')
  assert.equal(composerDraft(drafts, null), '')
})

test('clearing or deleting one draft leaves other conversations untouched', () => {
  const drafts = { 'conversation-a': 'A draft', 'conversation-b': 'B draft' }
  const cleared = setComposerDraft(drafts, 'conversation-a', '')
  assert.equal(composerDraft(cleared, 'conversation-a'), '')
  assert.equal(composerDraft(cleared, 'conversation-b'), 'B draft')

  const removed = removeComposerDraft(drafts, 'conversation-a')
  assert.equal(composerDraft(removed, 'conversation-a'), '')
  assert.equal(composerDraft(removed, 'conversation-b'), 'B draft')
  assert.equal(removeComposerDraft(removed, 'missing'), removed)
})
