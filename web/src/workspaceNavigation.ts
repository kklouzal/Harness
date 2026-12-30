import { readAgentPlaces, type AgentPlaces } from './agentPlaces.ts'
import { settingsSectionIds, type SettingsSectionId } from './settingsSections.ts'
import { workspaceViewIds, type WorkspaceViewId } from './viewArchitecture.ts'

export const WORKSPACE_NAVIGATION_KEY = 'harness.workspace-navigation.v1'

export type { SettingsSectionId } from './settingsSections.ts'
export type SettingsRegistryId = 'providers' | 'channels' | 'mcp'

export type WorkspaceNavigation = {
  view: WorkspaceViewId
  /** The open conversation's agent, else the one used last; views without an agent of their own start with it. */
  agentId: string | null
  conversationId: string | null
  settingsSection: SettingsSectionId
  settingsRegistry: SettingsRegistryId
  /** Memory Wiki's own agent; null until the Wiki has been shown. */
  wikiAgentId: string | null
  /** Where each agent's Wiki last was. */
  agentPlaces: AgentPlaces
}

type StorageReader = Pick<Storage, 'getItem'>
type StorageWriter = Pick<Storage, 'setItem'>

/** The Settings sections a route or a restored navigation may name: the ids of the one list in settingsSections.ts. */
export const settingsSections: readonly SettingsSectionId[] = settingsSectionIds
const settingsRegistries: readonly SettingsRegistryId[] = ['providers', 'channels', 'mcp']

function optionalId(value: unknown): string | null {
  return typeof value === 'string' && value.length > 0 ? value : null
}

/** Snapshots written before Chat had one conversation list also name a mode and the other mode's selection. The
 * conversation alone decides the mode now, so both are ignored. */
export function readWorkspaceNavigation(storage: StorageReader): WorkspaceNavigation | null {
  const raw = storage.getItem(WORKSPACE_NAVIGATION_KEY)
  if (!raw) return null
  try {
    const value: unknown = JSON.parse(raw)
    if (!value || typeof value !== 'object') return null
    const record = value as Record<string, unknown>
    if (typeof record.view !== 'string' || !workspaceViewIds.includes(record.view as WorkspaceViewId)) return null
    if (typeof record.settingsSection !== 'string' || !settingsSections.includes(record.settingsSection as SettingsSectionId)) return null
    if (typeof record.settingsRegistry !== 'string' || !settingsRegistries.includes(record.settingsRegistry as SettingsRegistryId)) return null
    return {
      view: record.view as WorkspaceViewId,
      agentId: optionalId(record.agentId),
      conversationId: optionalId(record.conversationId),
      settingsSection: record.settingsSection as SettingsSectionId,
      settingsRegistry: record.settingsRegistry as SettingsRegistryId,
      wikiAgentId: optionalId(record.wikiAgentId),
      agentPlaces: readAgentPlaces(record.agentPlaces),
    }
  } catch {
    return null
  }
}

export function writeWorkspaceNavigation(storage: StorageWriter, navigation: WorkspaceNavigation): void {
  storage.setItem(WORKSPACE_NAVIGATION_KEY, JSON.stringify(navigation))
}
