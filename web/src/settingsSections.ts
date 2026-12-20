/** One Settings destination: its rail entry and what the "Go to" palette searches. */
export type SettingsSectionEntry = {
  section: string
  /** The name in the rail and in the palette. */
  label: string
  /** The rail's second line. */
  hint: string
  /** Extra words the palette matches. */
  keywords: string
}

/** The sections of the Settings rail, in its order. The rail and the palette both read this list. */
export const settingsRailSections = [
  { section: 'connections', label: 'Connections', hint: 'Default providers and HTTPS', keywords: 'providers default roles https certificate models speech embeddings browser trust tls hostname companion' },
  { section: 'accounts', label: 'Accounts', hint: 'Sign-ins, roles and audit', keywords: 'users sign-ins roles audit invitations mail password recovery email smtp network' },
  { section: 'runtime', label: 'Runtime', hint: 'Context and command limits', keywords: 'context headroom timeouts goal ledger subagents limits devices captures sessions terminals tokens summaries commands retention' },
  { section: 'web-search', label: 'Web Search', hint: 'Brave API key and search defaults', keywords: 'brave api key' },
  { section: 'ebay', label: 'eBay', hint: 'Listing search keyset', keywords: 'ebay shopping listings buy keyset client id secret' },
  { section: 'rules', label: 'Rules', hint: 'Tool, shell and path deny rules', keywords: 'deny tool shell path guardrails allow block command policy' },
  { section: 'commands', label: 'Commands', hint: 'Slash-command templates', keywords: 'slash templates' },
  { section: 'language-packs', label: 'Language packs', hint: 'Language servers and toolchains', keywords: 'language servers toolchains diagnostics' },
  { section: 'storage', label: 'Storage', hint: 'Durability and housekeeping', keywords: 'retention housekeeping database usage' },
  { section: 'feedback', label: 'Feedback', hint: 'Review and overview', keywords: 'review triage overview' },
] as const satisfies readonly SettingsSectionEntry[]

/** The registries below the rail's sections, which have their own detail sections. */
export const settingsRegistrySections = [
  { section: 'channels', label: 'Channels', hint: 'Cloak accounts', keywords: 'cloak accounts adapter bot failed deliveries voice text authentication' },
  { section: 'mcp', label: 'MCP servers', hint: 'Remote tool servers', keywords: 'tools remote model context protocol' },
] as const satisfies readonly SettingsSectionEntry[]

/** Every Settings destination the palette offers, rail sections first. */
export const settingsPaletteSections = [...settingsRailSections, ...settingsRegistrySections] as const

/** A Settings section's id: what the rail selects, the palette opens and the route `#/settings/<section>` names. */
export type SettingsSectionId = typeof settingsPaletteSections[number]['section']

/** Every section id, from the one list above (viewRoute.ts and the restored navigation accept exactly these). */
export const settingsSectionIds: readonly SettingsSectionId[] = settingsPaletteSections.map((entry) => entry.section)
