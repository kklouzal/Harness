export const workspaceViewIds = ['chat', 'cron', 'agents', 'devices', 'memory-wiki', 'skill-library', 'channel-bindings', 'settings', 'help'] as const

export type WorkspaceViewId = typeof workspaceViewIds[number]

type WorkspaceViewDefinition = {
  label: string
  frame: 'rail-content'
}

export const workspaceViews: Record<WorkspaceViewId, WorkspaceViewDefinition> = {
  chat: { label: 'Chat', frame: 'rail-content' },
  cron: { label: 'Cron', frame: 'rail-content' },
  agents: { label: 'Agents', frame: 'rail-content' },
  devices: { label: 'Devices', frame: 'rail-content' },
  'memory-wiki': { label: 'Memory Wiki', frame: 'rail-content' },
  'skill-library': { label: 'Skill Library', frame: 'rail-content' },
  'channel-bindings': { label: 'Channel Bindings', frame: 'rail-content' },
  settings: { label: 'Settings', frame: 'rail-content' },
  help: { label: 'Help', frame: 'rail-content' },
}

export const workspaceClasses = {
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
} as const

export type WorkspaceViewRenderers<T> = Record<WorkspaceViewId, () => T>

export function renderWorkspaceView<T>(
  view: WorkspaceViewId,
  renderers: WorkspaceViewRenderers<T>,
): T {
  return renderers[view]()
}
