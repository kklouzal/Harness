const DEFAULT_AGENT_PROMPT_PREVIEW = 96

export function agentPromptPreview(prompt: string, maximum = DEFAULT_AGENT_PROMPT_PREVIEW): string {
  const normalized = prompt.trim().replace(/\s+/g, ' ')
  if (!normalized) return 'No system prompt'
  const boundedMaximum = Math.max(1, maximum)
  if (normalized.length <= boundedMaximum) return normalized
  if (boundedMaximum === 1) return '…'
  return `${normalized.slice(0, boundedMaximum - 1).trimEnd()}…`
}
