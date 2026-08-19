export const MIN_RESERVED_COMPLETION_TOKENS = 1
export const MAX_RESERVED_COMPLETION_TOKENS = 131_072

export function reservePercentage(tokens: number, contextMaximum: number | null): number | null {
  if (!Number.isInteger(tokens) || tokens < 0 || !contextMaximum || contextMaximum <= 0) return null
  return (tokens / contextMaximum) * 100
}

export function tokensFromPercentage(percentage: number, contextMaximum: number): number {
  if (!Number.isFinite(percentage) || percentage <= 0 || !Number.isInteger(contextMaximum) || contextMaximum <= 0) return 0
  return Math.max(1, Math.round((percentage / 100) * contextMaximum))
}

export function validateReservedCompletionTokens(tokens: number, contextMaximum: number | null): string | null {
  if (!Number.isInteger(tokens) || tokens < MIN_RESERVED_COMPLETION_TOKENS || tokens > MAX_RESERVED_COMPLETION_TOKENS) {
    return `Enter whole-token context headroom from ${MIN_RESERVED_COMPLETION_TOKENS.toLocaleString()} to ${MAX_RESERVED_COMPLETION_TOKENS.toLocaleString()}.`
  }
  if (contextMaximum !== null && tokens >= contextMaximum) {
    return `Context headroom must be less than the live context maximum of ${contextMaximum.toLocaleString()} tokens.`
  }
  return null
}
