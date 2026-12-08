import assert from 'node:assert/strict'
import test from 'node:test'
import {
  renderWorkspaceView,
  userWorkViewsText,
  workspaceClasses,
  workspaceViewIds,
  workspaceViews,
  type WorkspaceViewRenderers,
} from './viewArchitecture.ts'

test('every current view follows the canonical rail-content workspace frame', () => {
  assert.deepEqual(workspaceViewIds, ['chat', 'cron', 'agents', 'devices', 'memory-wiki', 'skill-library', 'channel-bindings', 'settings', 'usage', 'account', 'help'])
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
    body: 'workspace-body',
    surface: 'workspace-surface',
    surfaceHeader: 'surface-header',
    empty: 'workspace-empty',
    list: 'workspace-list',
    row: 'workspace-row',
    form: 'workspace-form',
    toolbar: 'workspace-toolbar',
  })
  assert.equal(new Set(Object.values(workspaceClasses)).size, Object.keys(workspaceClasses).length)
})

test('the canonical view renderer is exhaustive and evaluates only the active workspace', () => {
  const rendered: string[] = []
  const renderers: WorkspaceViewRenderers<string> = {
    chat: () => { rendered.push('chat'); return 'Chat workspace' },
    cron: () => { rendered.push('cron'); return 'Cron workspace' },
    agents: () => { rendered.push('agents'); return 'Agents workspace' },
    'memory-wiki': () => { rendered.push('memory-wiki'); return 'Memory Wiki workspace' },
    'skill-library': () => { rendered.push('skill-library'); return 'Skill Library workspace' },
    'channel-bindings': () => { rendered.push('channel-bindings'); return 'Channel Bindings workspace' },
    settings: () => { rendered.push('settings'); return 'Settings workspace' },
    help: () => { rendered.push('help'); return 'Help workspace' },
  }

  assert.equal(renderWorkspaceView('agents', renderers), 'Agents workspace')
  assert.deepEqual(rendered, ['agents'])
})

test('a User is pointed to every section of their own, and to no administrative one', () => {
  assert.equal(userWorkViewsText(), 'Chat, Cron, Agents, Devices, Memory Wiki, Skill Library, Usage and Account')
})
