import assert from 'node:assert/strict'
import test from 'node:test'
import { workspaceViewIds } from './viewArchitecture.ts'
import { viewFromRouteHash, viewRouteHash } from './viewRoute.ts'

test('every workspace view round-trips through its hash route', () => {
  for (const view of workspaceViewIds) assert.equal(viewFromRouteHash(viewRouteHash(view)), view)
  assert.equal(viewRouteHash('memory-wiki'), '#/memory-wiki')
})

test('other fragments and unknown routes never select a view', () => {
  for (const hash of ['', '#', '#workspace', '#message', '#/', '#/unknown', '#/settings/extra', '#settings', '#/Settings'])
    assert.equal(viewFromRouteHash(hash), null, hash)
})
