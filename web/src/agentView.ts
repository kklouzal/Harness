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

// ForegroundCommands on the server: a running command moves to the background after this long; null is never.
export const AGENT_BACKGROUND_AFTER_MIN = 5
export const AGENT_BACKGROUND_AFTER_MAX = 86_400

export function isAgentBackgroundAfter(value: unknown): value is number {
  return typeof value === 'number' && Number.isSafeInteger(value)
    && value >= AGENT_BACKGROUND_AFTER_MIN && value <= AGENT_BACKGROUND_AFTER_MAX
}

/** The editor's text: blank is never (null); anything else must be a whole number in range. */
export function parseAgentBackgroundAfter(text: string): { value: number | null } | { error: string } {
  const trimmed = text.trim()
  if (trimmed === '') return { value: null }
  const value = /^\d+$/.test(trimmed) ? Number(trimmed) : Number.NaN
  return isAgentBackgroundAfter(value)
    ? { value }
    : { error: `Enter a whole number from ${AGENT_BACKGROUND_AFTER_MIN} to ${AGENT_BACKGROUND_AFTER_MAX.toLocaleString()} seconds, or leave it blank for never.` }
}

// AgentGender on the server ('female', 'male' or null when unset) helps identify third-person references in voice.
export type AgentGender = 'female' | 'male'
export const AGENT_GENDER_OPTIONS: readonly { value: AgentGender | null; label: string }[] = [
  { value: null, label: 'Not set' }, { value: 'female', label: 'Female (she/her)' }, { value: 'male', label: 'Male (he/him)' }]

export function isAgentGender(value: unknown): value is AgentGender {
  return value === 'female' || value === 'male'
}

type AgentEditableFields = { name: string; systemPrompt: string; stepLimit: number | null; backgroundAfterSeconds: number | null; subagentNumber: number; gender: AgentGender | null }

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
    || saved.backgroundAfterSeconds !== draft.backgroundAfterSeconds
    || saved.subagentNumber !== draft.subagentNumber
    || saved.gender !== draft.gender
}

/** Whether another agent already has this name; names compare as the server stores them (trimmed), ignoring case. */
export function agentNameTaken(agents: readonly { id: string; name: string }[], name: string, ownId: string | null): boolean {
  const wanted = name.trim().toLowerCase()
  return wanted !== '' && agents.some((agent) => agent.id !== ownId && agent.name.trim().toLowerCase() === wanted)
}
