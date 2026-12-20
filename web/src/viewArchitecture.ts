export const workspaceViewIds = ['chat', 'cron', 'agents', 'devices', 'memory-wiki', 'skill-library', 'channel-bindings', 'settings', 'usage', 'account', 'help'] as const

export type WorkspaceViewId = typeof workspaceViewIds[number]

type WorkspaceViewDefinition = {
  label: string
  frame: 'rail-content'
  keywords: string
}

export const workspaceViews: Record<WorkspaceViewId, WorkspaceViewDefinition> = {
  chat: { label: 'Chat', keywords: 'messages chats conversations coding projects terminal', frame: 'rail-content' },
  cron: { label: 'Cron', keywords: 'scheduled jobs schedule reminders recurring automation timers', frame: 'rail-content' },
  agents: { label: 'Agents', keywords: 'assistants instructions prompts identity', frame: 'rail-content' },
  devices: { label: 'Devices', keywords: 'computers companion ssh remote servers voice devices', frame: 'rail-content' },
  'memory-wiki': { label: 'Memory Wiki', keywords: 'knowledge notes topics pages search', frame: 'rail-content' },
  'skill-library': { label: 'Skill Library', keywords: 'skills workflows', frame: 'rail-content' },
  usage: { label: 'Usage', keywords: 'statistics costs tokens spending', frame: 'rail-content' },
  account: { label: 'Account', keywords: 'profile password security sign out logout personal providers', frame: 'rail-content' },
  'channel-bindings': { label: 'Channel Bindings', keywords: 'channels cloak bots forum voice rooms permissions', frame: 'rail-content' },
  settings: { label: 'Settings', keywords: 'configuration preferences administration', frame: 'rail-content' },
  help: { label: 'Help', keywords: 'guide documentation getting started tutorial', frame: 'rail-content' },
}

/** Views only an Administrator has. Others neither list nor mount them; the server enforces the same independently. */
export const administrativeViewIds: readonly WorkspaceViewId[] = ['channel-bindings', 'settings']

const isAdministrativeView = (view: WorkspaceViewId): boolean => administrativeViewIds.includes(view)

export const visibleWorkspaceViewIds = (role: 'User' | 'Administrator'): readonly WorkspaceViewId[] =>
  role === 'Administrator' ? workspaceViewIds : workspaceViewIds.filter((view) => !isAdministrativeView(view))

/** Where a User's own work is, as prose ("Chat, Cron and Account"): every view a User has except Help. */
export function userWorkViewsText(): string {
  const labels = visibleWorkspaceViewIds('User').filter((view) => view !== 'help').map((view) => workspaceViews[view].label)
  return labels.length > 1 ? `${labels.slice(0, -1).join(', ')} and ${labels.at(-1)}` : labels.join('')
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
