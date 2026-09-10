const MIN_RESERVED_COMPLETION_TOKENS = 1
const MAX_RESERVED_COMPLETION_TOKENS = 131_072
const MIN_EXEC_TIMEOUT_SECONDS = 1
const MAX_FOREGROUND_EXEC_TIMEOUT_SECONDS = 86_400
const MAX_BACKGROUND_EXEC_TIMEOUT_SECONDS = 604_800
const MIN_INTERACTIVE_SESSION_LIMIT = 1
const MAX_INTERACTIVE_SESSION_LIMIT = 8
const MIN_SUMMARY_TARGET_CHARACTERS = 512
const MAX_SUMMARY_TARGET_CHARACTERS = 32_768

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

export function validateExecTimeoutSeconds(
  seconds: number,
  kind: 'foreground' | 'background',
): string | null {
  const maximum = kind === 'foreground'
    ? MAX_FOREGROUND_EXEC_TIMEOUT_SECONDS
    : MAX_BACKGROUND_EXEC_TIMEOUT_SECONDS
  if (!Number.isInteger(seconds) || seconds < MIN_EXEC_TIMEOUT_SECONDS || seconds > maximum) {
    return `Enter whole seconds for the ${kind} exec limit from ${MIN_EXEC_TIMEOUT_SECONDS.toLocaleString()} to ${maximum.toLocaleString()}.`
  }
  return null
}

export function validateInteractiveSessionLimit(limit: number): string | null {
  if (!Number.isInteger(limit) || limit < MIN_INTERACTIVE_SESSION_LIMIT || limit > MAX_INTERACTIVE_SESSION_LIMIT) {
    return `Enter an interactive terminal limit from ${MIN_INTERACTIVE_SESSION_LIMIT} to ${MAX_INTERACTIVE_SESSION_LIMIT}.`
  }
  return null
}

export function validateSummaryTargetCharacters(
  characters: number,
  kind: 'archive' | 'recent',
): string | null {
  if (!Number.isInteger(characters) || characters < MIN_SUMMARY_TARGET_CHARACTERS || characters > MAX_SUMMARY_TARGET_CHARACTERS) {
    return `Enter whole characters for the ${kind} summary target from ${MIN_SUMMARY_TARGET_CHARACTERS.toLocaleString()} to ${MAX_SUMMARY_TARGET_CHARACTERS.toLocaleString()}.`
  }
  return null
}

export function validateGoalLedgerMaxTokens(tokens: number): string | null {
  if (!Number.isInteger(tokens) || tokens < 1 || tokens > 131_072) {
    return 'Enter maximum goal ledger tokens as a whole number from 1 to 131,072.'
  }
  return null
}
