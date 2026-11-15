export const AGENT_SYSTEM_PROMPT_MAX_BYTES = 48 * 1024

export function agentSystemPromptBytes(prompt: string): number {
  return new TextEncoder().encode(prompt).length
}

const DEFAULT_AGENT_PROMPT_PREVIEW = 96

// RunStepLimit on the server: the provider calls one run may make; null is unlimited.
export const AGENT_STEP_LIMIT_MIN = 1
export const AGENT_STEP_LIMIT_MAX = 10_000

export function isAgentStepLimit(value: unknown): value is number {
  return typeof value === 'number' && Number.isSafeInteger(value)
    && value >= AGENT_STEP_LIMIT_MIN && value <= AGENT_STEP_LIMIT_MAX
}

/** The editor's text: blank is unlimited (null); anything else must be a whole number in range. */
export function parseAgentStepLimit(text: string): { value: number | null } | { error: string } {
  const trimmed = text.trim()
  if (trimmed === '') return { value: null }
  const value = /^\d+$/.test(trimmed) ? Number(trimmed) : Number.NaN
  return isAgentStepLimit(value)
    ? { value }
    : { error: `Enter a whole number from ${AGENT_STEP_LIMIT_MIN} to ${AGENT_STEP_LIMIT_MAX.toLocaleString()}, or leave it blank for no limit.` }
}

// AgentPronouns on the server: at most three, each 1 to 20 letters (apostrophes and hyphens allowed), distinct ignoring
// case. The Audience threshold reads them to tell a voice line that speaks about the agent.
export const AGENT_PRONOUNS_MAX = 3
export const AGENT_PRONOUN_MAX_LENGTH = 20
export const AGENT_PRONOUN_PRESETS: readonly (readonly string[])[] = [['she', 'her', 'hers'], ['he', 'him', 'his'], ['they', 'them', 'theirs']]

export function isAgentPronounList(value: unknown): value is string[] {
  return Array.isArray(value) && value.length <= AGENT_PRONOUNS_MAX
    && value.every((pronoun) => typeof pronoun === 'string' && pronoun.length > 0)
}

/** The editor's entries as the server stores them (blank entries dropped, the rest trimmed and in order), or why not. */
export function parseAgentPronouns(entries: readonly string[]): { value: string[] } | { error: string } {
  const value = entries.map((entry) => entry.trim().normalize('NFC')).filter((entry) => entry !== '')
  if (value.length > AGENT_PRONOUNS_MAX) return { error: `Set at most ${AGENT_PRONOUNS_MAX} pronouns.` }
  for (const pronoun of value) {
    if (!/^[\p{L}'’-]+$/u.test(pronoun) || !/\p{L}/u.test(pronoun) || [...pronoun].length > AGENT_PRONOUN_MAX_LENGTH)
      return { error: `“${pronoun}” is not a pronoun: use 1 to ${AGENT_PRONOUN_MAX_LENGTH} letters (apostrophes and hyphens allowed).` }
  }
  if (new Set(value.map((pronoun) => pronoun.toLowerCase())).size !== value.length) return { error: 'Each pronoun may appear only once.' }
  return { value }
}

type AgentEditableFields = { name: string; systemPrompt: string; stepLimit: number | null; pronouns: readonly string[] }

export function agentPromptPreview(prompt: string, maximum = DEFAULT_AGENT_PROMPT_PREVIEW): string {
  const normalized = prompt.trim().replace(/\s+/g, ' ')
  if (!normalized) return 'No system prompt'
  const boundedMaximum = Math.max(1, maximum)
  if (normalized.length <= boundedMaximum) return normalized
  if (boundedMaximum === 1) return '…'
  return `${normalized.slice(0, boundedMaximum - 1).trimEnd()}…`
}

export function agentDraftIsDirty(
  saved: AgentEditableFields,
  draft: AgentEditableFields,
): boolean {
  return saved.name !== draft.name || saved.systemPrompt !== draft.systemPrompt
    || saved.stepLimit !== draft.stepLimit
    || saved.pronouns.length !== draft.pronouns.length || saved.pronouns.some((pronoun, index) => pronoun !== draft.pronouns[index])
}

/** Whether another agent already has this name; names compare as the server stores them (trimmed), ignoring case. */
export function agentNameTaken(agents: readonly { id: string; name: string }[], name: string, ownId: string | null): boolean {
  const wanted = name.trim().toLowerCase()
  return wanted !== '' && agents.some((agent) => agent.id !== ownId && agent.name.trim().toLowerCase() === wanted)
}
