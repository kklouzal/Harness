import { workspaceViewIds, type WorkspaceViewId } from './viewArchitecture.ts'

export const WORKSPACE_NAVIGATION_KEY = 'harness.workspace-navigation.v1'

export type SettingsSectionId = 'connections' | 'channels' | 'runtime' | 'storage' | 'web-search' | 'rules' | 'commands' | 'language-packs'
export type SettingsRegistryId = 'providers' | 'channels'
/** The Chat page's rail: ordinary conversations, or coding projects and their conversations. */
export type ChatMode = 'conversation' | 'coding'

export type WorkspaceNavigation = {
  view: WorkspaceViewId
  agentId: string | null
  conversationId: string | null
  settingsSection: SettingsSectionId
  settingsRegistry: SettingsRegistryId
  wikiPageId: string | null
  chatMode: ChatMode
}

type StorageReader = Pick<Storage, 'getItem'>
type StorageWriter = Pick<Storage, 'setItem'>

const settingsSections: readonly SettingsSectionId[] = ['connections', 'channels', 'runtime', 'storage', 'web-search', 'rules', 'commands', 'language-packs']
const settingsRegistries: readonly SettingsRegistryId[] = ['providers', 'channels']
const chatModes: readonly ChatMode[] = ['conversation', 'coding']

function optionalId(value: unknown): string | null {
  return typeof value === 'string' && value.length > 0 ? value : null
}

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
    // Snapshots written before the Coding mode existed have no chatMode; they were Conversation mode.
    if (record.chatMode !== undefined && (typeof record.chatMode !== 'string' || !chatModes.includes(record.chatMode as ChatMode))) return null
    return {
      view: record.view as WorkspaceViewId,
      agentId: optionalId(record.agentId),
      conversationId: optionalId(record.conversationId),
      settingsSection: record.settingsSection as SettingsSectionId,
      settingsRegistry: record.settingsRegistry as SettingsRegistryId,
      wikiPageId: optionalId(record.wikiPageId),
      chatMode: (record.chatMode as ChatMode | undefined) ?? 'conversation',
    }
  } catch {
    return null
  }
}

export function writeWorkspaceNavigation(storage: StorageWriter, navigation: WorkspaceNavigation): void {
  storage.setItem(WORKSPACE_NAVIGATION_KEY, JSON.stringify(navigation))
}
