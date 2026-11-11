import assert from 'node:assert/strict'
import test from 'node:test'
import { chatSetupCopy, chatSetupNeed, type ChatSetupFacts } from './chatSetup.ts'

const ready: ChatSetupFacts = { noChatProvider: false, providersLoaded: true, chatProviderCount: 1, agentsLoaded: true, agentCount: 1 }

test('a new installation needs a provider first, then nothing once one is chosen and an agent exists', () => {
  assert.equal(chatSetupNeed({ ...ready, noChatProvider: true, chatProviderCount: 0 }), 'provider')
  assert.equal(chatSetupNeed(ready), null)
})

test('providers that can chat without one chosen for new conversations is its own step', () => {
  assert.equal(chatSetupNeed({ ...ready, noChatProvider: true, chatProviderCount: 2 }), 'provider-choice')
})

test('nothing is said about providers before the status and the list are known', () => {
  assert.equal(chatSetupNeed({ ...ready, noChatProvider: null, chatProviderCount: 0 }), null)
  assert.equal(chatSetupNeed({ ...ready, noChatProvider: true, providersLoaded: false, chatProviderCount: 0 }), null)
})

test('a missing agent is named after the provider, and only once the agent list is read', () => {
  assert.equal(chatSetupNeed({ ...ready, agentCount: 0 }), 'agent')
  assert.equal(chatSetupNeed({ ...ready, agentCount: 0, agentsLoaded: false }), null)
  assert.equal(chatSetupNeed({ ...ready, noChatProvider: true, chatProviderCount: 0, agentCount: 0 }), 'provider')
})

test('an Administrator is sent to Settings, a User is told whom to ask and never offered Settings', () => {
  for (const need of ['provider', 'provider-choice'] as const) {
    const admin = chatSetupCopy(need, true), user = chatSetupCopy(need, false)
    assert.equal(admin.actions[0]!.target, 'connections')
    assert.match(admin.description, /Settings → Connections/)
    assert.deepEqual(user.actions.map((action) => action.target), ['account'])
    assert.match(user.description, /Administrator/)
    assert.doesNotMatch(user.description, /Settings/)
    assert.ok(admin.statusLabel && user.statusLabel)
  }
  for (const administrator of [true, false])
    assert.deepEqual(chatSetupCopy('agent', administrator).actions, [{ label: 'Go to Agents', target: 'agents' }])
})
