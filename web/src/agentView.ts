export const AGENT_SYSTEM_PROMPT_MAX_BYTES = 48 * 1024

export function agentSystemPromptBytes(prompt: string): number {
  return new TextEncoder().encode(prompt).length
}

const DEFAULT_AGENT_PROMPT_PREVIEW = 96

type AgentEditableFields = { name: string; systemPrompt: string }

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
}
