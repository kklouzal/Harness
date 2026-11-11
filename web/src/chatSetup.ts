// What a new instance (or a new account) still needs before a conversation can start, and what Chat and the system
// status say about it. A conversation needs a provider chosen for the account's new conversations (a shared default
// an Administrator sets, or the account's own preference) and an agent. Until both exist, Chat says which is missing
// and where to add it: an Administrator is sent to Settings, a User is told whom to ask.

/** The first thing missing, in the order a new Administrator meets them; null when a conversation can start. */
export type ChatSetupNeed =
  /** No enabled provider that can chat is visible to the account. */
  | 'provider'
  /** Chat providers exist, but none is chosen for this account's new conversations. */
  | 'provider-choice'
  | 'agent'

export type ChatSetupFacts = {
  /** `GET /api/provider/status` answered `no_chat_provider`; null while that is not known (unread, or failed otherwise). */
  noChatProvider: boolean | null
  /** The account's visible provider list has been read. */
  providersLoaded: boolean
  /** Enabled visible providers that take chat prompts. */
  chatProviderCount: number
  agentsLoaded: boolean
  agentCount: number
}

export function chatSetupNeed(facts: ChatSetupFacts): ChatSetupNeed | null {
  // Which of the two provider hints applies depends on the list: say nothing until it is read.
  if (facts.noChatProvider === true && facts.providersLoaded) return facts.chatProviderCount === 0 ? 'provider' : 'provider-choice'
  if (facts.agentsLoaded && facts.agentCount === 0) return 'agent'
  return null
}

/** Where a setup hint sends the person. */
export type ChatSetupTarget = 'connections' | 'account' | 'agents'

export type ChatSetupCopy = {
  title: string
  description: string
  /** The step this account can take itself; a User's provider hint has only the second one. */
  actions: { label: string; target: ChatSetupTarget }[]
  /** The system-status summary's word for the provider, in place of a provider and model name. */
  statusLabel: string | null
}

export function chatSetupCopy(need: ChatSetupNeed, administrator: boolean): ChatSetupCopy {
  if (need === 'agent') return {
    title: 'Create an agent first',
    description: 'An agent is the assistant you talk to: a name and its instructions. There is none yet, so no conversation can start.',
    actions: [{ label: 'Go to Agents', target: 'agents' }],
    statusLabel: null,
  }
  if (need === 'provider') return administrator ? {
    title: 'Add a provider first',
    description: 'Harness has no model server to talk to yet. Add one under Settings → Connections: the first one is used for new conversations. '
      + 'You can also sign in to your own Codex or Claude Code under Account.',
    actions: [{ label: 'Add a provider', target: 'connections' }, { label: 'Open Account', target: 'account' }],
    statusLabel: 'No provider',
  } : {
    title: 'No provider yet',
    description: 'No provider is available to your account, so no conversation can start. Ask an Administrator to add one, '
      + 'or sign in to your own Codex or Claude Code under Account.',
    actions: [{ label: 'Open Account', target: 'account' }],
    statusLabel: 'No provider',
  }
  return administrator ? {
    title: 'Choose a provider for new conversations',
    description: 'Providers are registered, but none is chosen for new conversations. Choose one under Settings → Connections '
      + '(New conversations), or set a preference of your own under Account.',
    actions: [{ label: 'Open Connections', target: 'connections' }, { label: 'Open Account', target: 'account' }],
    statusLabel: 'No provider',
  } : {
    title: 'Choose your provider',
    description: 'No provider is chosen for your new conversations. Choose one under Account, or ask an Administrator to set one for everyone.',
    actions: [{ label: 'Open Account', target: 'account' }],
    statusLabel: 'No provider',
  }
}
