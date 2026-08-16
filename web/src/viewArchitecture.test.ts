import assert from 'node:assert/strict'
import test from 'node:test'
import { workspaceClasses, workspaceViewIds, workspaceViews } from './viewArchitecture.ts'

test('every current view follows the canonical rail-content workspace frame', () => {
  assert.deepEqual(workspaceViewIds, ['chat', 'agents', 'settings'])
  for (const viewId of workspaceViewIds) {
    assert.equal(workspaceViews[viewId].frame, 'rail-content')
    assert.ok(workspaceViews[viewId].label)
  }
})

test('shared workspace primitives have one stable class contract for future views', () => {
  assert.deepEqual(workspaceClasses, {
    frame: 'workspace-frame',
    pane: 'workspace-pane',
    rail: 'workspace-rail',
    content: 'workspace-content',
    header: 'workspace-header',
    surface: 'workspace-surface',
    list: 'workspace-list',
    row: 'workspace-row',
    form: 'workspace-form',
    toolbar: 'workspace-toolbar',
  })
  assert.equal(new Set(Object.values(workspaceClasses)).size, Object.keys(workspaceClasses).length)
})
