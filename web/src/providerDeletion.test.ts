import assert from 'node:assert/strict'
import test from 'node:test'
import { providerDeletionBlocker, providerDeletionConsequences, providerDeletionPath, type ProviderDeletionPreview } from './providerDeletion.ts'

const consequences = (value: ProviderDeletionPreview) => providerDeletionConsequences(value).join('\n')

const preview = (overrides: Partial<ProviderDeletionPreview> = {}): ProviderDeletionPreview => ({
  scope: 'personal', affectedOwners: 0, projectCount: 0, personalPreferenceCount: 0, retiring: false, ownersPending: 0,
  providerId: 'old', providerName: 'Old provider', conversationCount: 2, defaultRoles: [], activeWork: false,
  replacementProviderId: 'default', replacementProviderName: 'Default provider', replacementModel: 'new-model', blocker: null,
  ...overrides,
})

test('provider removal consequences explain migration and preserved history', () => {
  const result = consequences(preview())
  assert.match(result, /2 conversations will move/)
  assert.match(result, /Default provider/)
  assert.match(result, /new-model/)
  assert.match(result, /channel and scheduled-job/)
  assert.match(result, /reasoning and continuation settings will be reset/)
  assert.match(result, /historical provider\/model attribution will be preserved/)
  assert.equal(providerDeletionBlocker(preview()), null)
  assert.match(consequences(preview({ conversationCount: 1 })), /1 conversation will move/)
})

test('provider removal prevents defaults, active work, and missing replacement', () => {
  assert.equal(providerDeletionBlocker(preview({ blocker: 'Server conflict' })), 'Server conflict')
  assert.match(providerDeletionBlocker(preview({ defaultRoles: ['embeddings', 'chat'] }))!, /embeddings, chat/)
  assert.match(providerDeletionBlocker(preview({ activeWork: true }))!, /queued or running/)
  assert.match(providerDeletionBlocker(preview({ replacementProviderId: null }))!, /default chat/)
  assert.match(providerDeletionBlocker(preview({ replacementModel: null }))!, /default chat/)
})

test('unreferenced providers can be removed without a replacement', () => {
  const value = preview({ conversationCount: 0, replacementProviderId: null, replacementProviderName: null, replacementModel: null })
  assert.equal(providerDeletionBlocker(value), null)
  const result = consequences(value)
  assert.match(result, /No conversations need to be moved/)
  assert.doesNotMatch(result, /null/)
})

test('provider removal binds the confirmed count and replacement to the delete request', () => {
  const value = preview({ replacementModel: 'models/new model?size=small&mode=chat' })
  const url = new URL(providerDeletionPath(value), 'https://harness.example')
  assert.equal(url.pathname, '/api/providers/old')
  assert.equal(url.searchParams.get('expectedConversationCount'), '2')
  assert.equal(url.searchParams.get('expectedReplacementProviderId'), 'default')
  assert.equal(url.searchParams.get('expectedReplacementModel'), value.replacementModel)
  assert.throws(() => providerDeletionPath(preview({ replacementProviderId: null })), /requires a replacement/)
})

test('zero-conversation removal still guards against conversations appearing after confirmation', () => {
  assert.equal(providerDeletionPath(preview({ conversationCount: 0 })), '/api/providers/old?expectedConversationCount=0')
})

test('a removal preview must describe the requested provider with exact field types', async () => {
  const { decodeProviderDeletionPreview } = await import('./providerDeletion.ts')
  assert.deepEqual(decodeProviderDeletionPreview(preview(), 'old'), preview())
  assert.deepEqual(decodeProviderDeletionPreview(preview({ replacementProviderId: null, replacementProviderName: null,
    replacementModel: null, conversationCount: 0, defaultRoles: ['chat'] }), 'old').defaultRoles, ['chat'])
  for (const invalid of [null, preview({ providerId: 'other' }), { ...preview(), conversationCount: '2' },
    { ...preview(), conversationCount: -1 }, { ...preview(), defaultRoles: 'chat' }, { ...preview(), activeWork: 'no' },
    { ...preview(), replacementModel: '' }, { ...preview(), blocker: 3 }])
    assert.throws(() => decodeProviderDeletionPreview(invalid, 'old'), /preview is invalid/)
})

test('another account\'s running work delays a shared removal instead of blocking it, and only counts are shown', () => {
  const shared = preview({ scope: 'instance', activeWork: true, affectedOwners: 3, projectCount: 1, personalPreferenceCount: 2,
    blocker: 'Some accounts have queued or running work on this provider.' })
  assert.equal(providerDeletionBlocker(shared), null)
  const text = consequences(shared)
  assert.match(text, /3 accounts use this shared service/)
  assert.match(text, /1 project default and 2 personal Chat preferences/)
  assert.match(text, /New work stops now/)
  // What the Administrator can settle still blocks.
  assert.match(providerDeletionBlocker({ ...shared, defaultRoles: ['Chat'], blocker: null })!, /Chat/)
  assert.ok(providerDeletionBlocker({ ...shared, replacementProviderId: null, blocker: 'Choose a default' }))
  // A personal provider's active work remains the owner's to finish.
  assert.ok(providerDeletionBlocker(preview({ activeWork: true })))
})
