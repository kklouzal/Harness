import assert from 'node:assert/strict'
import test from 'node:test'
import { workspaceViewIds } from './viewArchitecture.ts'
import { routeFromHash, viewFromRouteHash, viewRouteHash } from './viewRoute.ts'
import { helpTopics } from './helpTopics.ts'
import { settingsSections } from './workspaceNavigation.ts'

test('every workspace view round-trips through its hash route', () => {
  for (const view of workspaceViewIds) assert.equal(viewFromRouteHash(viewRouteHash(view)), view)
  assert.equal(viewRouteHash('memory-wiki'), '#/memory-wiki')
})

test('other fragments and unknown routes never select a view', () => {
  for (const hash of ['', '#', '#workspace', '#message', '#/', '#/unknown', '#/settings/extra', '#settings', '#/Settings'])
    assert.equal(viewFromRouteHash(hash), null, hash)
})

test('a Settings section round-trips through its route, and only Settings carries one', () => {
  for (const section of settingsSections) {
    assert.equal(viewRouteHash('settings', section), `#/settings/${section}`)
    assert.deepEqual(routeFromHash(`#/settings/${section}`), { view: 'settings', settingsSection: section })
  }
  assert.deepEqual(routeFromHash('#/settings'), { view: 'settings', settingsSection: null })
  assert.equal(viewRouteHash('cron', 'runtime'), '#/cron')
  assert.equal(viewFromRouteHash('#/settings/runtime'), 'settings')
  for (const hash of ['#/settings/', '#/settings/extra', '#/settings/runtime/more', '#/cron/runtime', '#/settings/Runtime'])
    assert.equal(routeFromHash(hash), null, hash)
})

test('only known Help topic links restore Help, including its provider references', () => {
  for (const topic of helpTopics) {
    const hash = '#' + topic.id
    assert.equal(viewRouteHash('help', null, topic.id), hash)
    assert.deepEqual(routeFromHash(hash), { view: 'help', settingsSection: null, helpTopic: topic.id })
  }
  assert.equal(viewRouteHash('chat', null, 'help-chat'), '#/chat')
  for (const hash of ['#help-', '#help-invented', '#help-chat/extra', '#/help-chat', 'xhelp-chat', '#help-devices?foo'])
    assert.equal(routeFromHash(hash), null, hash)
})
