import type { SettingsSectionId } from './workspaceNavigation.ts'

/** One Settings destination: its rail entry and what the "Go to" palette searches. */
export type SettingsSectionEntry = {
  section: SettingsSectionId
  /** The name in the rail and in the palette. */
  label: string
  /** The rail's second line. */
  hint: string
  /** Extra words the palette matches. */
  keywords: string
}

/** The sections of the Settings rail, in its order. The rail and the palette both read this list. */
export const settingsRailSections: readonly SettingsSectionEntry[] = [
  { section: 'connections', label: 'Connections', hint: 'Default providers and HTTPS', keywords: 'providers default roles https certificate' },
  { section: 'accounts', label: 'Accounts', hint: 'Sign-ins, roles and audit', keywords: 'users sign-ins roles audit invitations mail' },
  { section: 'runtime', label: 'Runtime', hint: 'Context and command limits', keywords: 'context headroom timeouts goal ledger subagents limits devices captures' },
  { section: 'web-search', label: 'Web Search', hint: 'Brave API key and search defaults', keywords: 'brave api key' },
  { section: 'rules', label: 'Rules', hint: 'Tool, shell and path deny rules', keywords: 'deny tool shell path guardrails' },
  { section: 'commands', label: 'Commands', hint: 'Slash-command templates', keywords: 'slash templates' },
  { section: 'language-packs', label: 'Language packs', hint: 'Language servers and toolchains', keywords: 'language servers toolchains diagnostics' },
  { section: 'storage', label: 'Storage', hint: 'Durability and housekeeping', keywords: 'retention housekeeping database usage' },
  { section: 'feedback', label: 'Feedback', hint: 'Review and overview', keywords: 'review triage overview' },
]

/** The registries below the rail's sections, which have their own detail sections. */
export const settingsRegistrySections: readonly SettingsSectionEntry[] = [
  { section: 'channels', label: 'Channel accounts', hint: 'Cloak accounts', keywords: 'cloak adapter bot' },
  { section: 'mcp', label: 'MCP servers', hint: 'Remote tool servers', keywords: 'tools remote model context protocol' },
]

/** Every Settings destination the palette offers, rail sections first. */
export const settingsPaletteSections: readonly SettingsSectionEntry[] = [...settingsRailSections, ...settingsRegistrySections]
