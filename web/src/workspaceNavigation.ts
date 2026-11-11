import { readAgentPlaces, type AgentPlaces } from './agentPlaces.ts'
import { workspaceViewIds, type WorkspaceViewId } from './viewArchitecture.ts'

export const WORKSPACE_NAVIGATION_KEY = 'harness.workspace-navigation.v1'

export type SettingsSectionId = 'connections' | 'accounts' | 'channels' | 'mcp' | 'runtime' | 'storage' | 'web-search' | 'rules' | 'commands' | 'language-packs' | 'feedback'
export type SettingsRegistryId = 'providers' | 'channels' | 'mcp'
/** The Chat page's rail: ordinary conversations, or coding projects and their conversations. */
export type ChatMode = 'conversation' | 'coding'
/** One Chat page mode's selection: the agent shown and, when one is open, its conversation of that mode. */
export type ChatSelection = { agentId: string; conversationId: string | null }

export type WorkspaceNavigation = {
  view: WorkspaceViewId
  /** The shown selection, which belongs to `chatMode` (and whose agent views without their own selection share). */
  agentId: string | null
  conversationId: string | null
  settingsSection: SettingsSectionId
  settingsRegistry: SettingsRegistryId
  /** Memory Wiki's own agent; null until the Wiki has been shown. */
  wikiAgentId: string | null
  chatMode: ChatMode
  /** The other Chat page mode's last selection, restored when the mode is switched back. */
  otherModeSelection: ChatSelection | null
  /** Where each agent's views last were. */
  agentPlaces: AgentPlaces
}

type StorageReader = Pick<Storage, 'getItem'>
type StorageWriter = Pick<Storage, 'setItem'>

export const settingsSections: readonly SettingsSectionId[] = ['connections', 'accounts', 'channels', 'mcp', 'runtime', 'storage', 'web-search', 'rules', 'commands', 'language-packs', 'feedback']
const settingsRegistries: readonly SettingsRegistryId[] = ['providers', 'channels', 'mcp']
const chatModes: readonly ChatMode[] = ['conversation', 'coding']

function optionalId(value: unknown): string | null {
  return typeof value === 'string' && value.length > 0 ? value : null
}

/** A malformed selection is no selection, as for the other optional identifiers. */
function optionalSelection(value: unknown): ChatSelection | null {
  if (!value || typeof value !== 'object') return null
  const record = value as Record<string, unknown>
  const agentId = optionalId(record.agentId)
  return agentId ? { agentId, conversationId: optionalId(record.conversationId) } : null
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
    // Snapshots written before the Coding mode existed have no chatMode; they were Chat mode.
    if (record.chatMode !== undefined && (typeof record.chatMode !== 'string' || !chatModes.includes(record.chatMode as ChatMode))) return null
    return {
      view: record.view as WorkspaceViewId,
      agentId: optionalId(record.agentId),
      conversationId: optionalId(record.conversationId),
      settingsSection: record.settingsSection as SettingsSectionId,
      settingsRegistry: record.settingsRegistry as SettingsRegistryId,
      wikiAgentId: optionalId(record.wikiAgentId),
      chatMode: (record.chatMode as ChatMode | undefined) ?? 'conversation',
      // Snapshots written before per-mode selections hold only the shown mode's selection.
      otherModeSelection: optionalSelection(record.otherModeSelection),
      agentPlaces: readAgentPlaces(record.agentPlaces),
    }
  } catch {
    return null
  }
}

export function writeWorkspaceNavigation(storage: StorageWriter, navigation: WorkspaceNavigation): void {
  storage.setItem(WORKSPACE_NAVIGATION_KEY, JSON.stringify(navigation))
}
