import { helpTopics, type HelpTopicId } from './helpTopics.ts'
import { workspaceViewIds, type WorkspaceViewId } from './viewArchitecture.ts'
import { settingsSections, type SettingsSectionId } from './workspaceNavigation.ts'

// The active workspace view is addressable as a hash route (#/cron), so browser Back/Forward move between views and
// a reload reopens the same view. Settings also names its section (#/settings/runtime), so a section can be linked,
// reopened after a restart and stepped through with Back. Help keeps its existing topic links.
// Other selection (agent, conversation, page) stays in same-tab session restore.

export type ViewRoute = { view: WorkspaceViewId; settingsSection: SettingsSectionId | null; helpTopic?: HelpTopicId }

export function viewRouteHash(view: WorkspaceViewId, settingsSection: SettingsSectionId | null = null, helpTopic: HelpTopicId | null = null): string {
  if (view === 'help' && helpTopic) return `#${helpTopic}`
  return view === 'settings' && settingsSection ? `#/settings/${settingsSection}` : `#/${view}`
}

/** The view (and Settings section) a location hash names, or null for any other fragment (such as an in-page
 * skip-link target, or a section that does not exist), which must not change the view. */
export function routeFromHash(hash: string): ViewRoute | null {
  if (!hash.startsWith('#/')) {
    if (!hash.startsWith('#')) return null
    const id = hash.slice(1)
    const topic = helpTopics.find(item => item.id === id)
    return topic ? { view: 'help', settingsSection: null, helpTopic: topic.id } : null
  }
  const name = hash.slice(2)
  const view = workspaceViewIds.find((candidate) => candidate === name)
  if (view) return { view, settingsSection: null }
  if (!name.startsWith('settings/')) return null
  const settingsSection = settingsSections.find((section) => section === name.slice('settings/'.length))
  return settingsSection ? { view: 'settings', settingsSection } : null
}

export function viewFromRouteHash(hash: string): WorkspaceViewId | null {
  return routeFromHash(hash)?.view ?? null
}
