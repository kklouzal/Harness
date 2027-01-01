import type { RuntimeSettings } from './appTypes.ts'
import { isRecord } from './jsonValues.ts'
import { MAXIMUM_GOAL_FOLLOW_UPS } from './goal.ts'
import { MAXIMUM_TASK_LEDGER_CONTINUATIONS } from './taskLedger.ts'

const MIN_RESERVED_COMPLETION_TOKENS = 1
const MAX_RESERVED_COMPLETION_TOKENS = 131_072
const MIN_EXEC_TIMEOUT_SECONDS = 1
const MAX_FOREGROUND_EXEC_TIMEOUT_SECONDS = 86_400
const MAX_BACKGROUND_EXEC_TIMEOUT_SECONDS = 604_800
const MIN_INTERACTIVE_SESSION_LIMIT = 1
const MAX_INTERACTIVE_SESSION_LIMIT = 8
const MIN_SUMMARY_TARGET_CHARACTERS = 512
const MAX_SUMMARY_TARGET_CHARACTERS = 32_768
const MIN_DEVICE_CAPTURE_RETENTION_DAYS = 1
const MAX_DEVICE_CAPTURE_RETENTION_DAYS = 365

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

export function validateDeviceCaptureRetentionDays(days: number): string | null {
  if (!Number.isInteger(days) || days < MIN_DEVICE_CAPTURE_RETENTION_DAYS || days > MAX_DEVICE_CAPTURE_RETENTION_DAYS) {
    return `Enter whole days to keep device captures from ${MIN_DEVICE_CAPTURE_RETENTION_DAYS} to ${MAX_DEVICE_CAPTURE_RETENTION_DAYS}.`
  }
  return null
}

export function validateTaskLedgerContinuations(times: number): string | null {
  if (!Number.isInteger(times) || times < 0 || times > MAXIMUM_TASK_LEDGER_CONTINUATIONS) {
    return `Enter how many times in a row the agent may go on by itself, from 0 to ${MAXIMUM_TASK_LEDGER_CONTINUATIONS}.`
  }
  return null
}

export function validateGoalFollowUps(times: number): string | null {
  if (!Number.isInteger(times) || times < 1 || times > MAXIMUM_GOAL_FOLLOW_UPS) {
    return `Enter how many times to send the agent on until its goal pauses, from 1 to ${MAXIMUM_GOAL_FOLLOW_UPS}.`
  }
  return null
}

const integerIn = (value: unknown, minimum: number, maximum: number): value is number =>
  typeof value === 'number' && Number.isSafeInteger(value) && value >= minimum && value <= maximum

/** Runtime settings as GET/PUT /api/settings return them: the persisted values
 * within the server's write bounds and the optimistic-concurrency revision. */
export function decodeRuntimeSettings(value: unknown): RuntimeSettings {
  if (!isRecord(value)
      || !integerIn(value.reservedCompletionTokens, MIN_RESERVED_COMPLETION_TOKENS, MAX_RESERVED_COMPLETION_TOKENS)
      || !integerIn(value.foregroundExecTimeoutSeconds, MIN_EXEC_TIMEOUT_SECONDS, MAX_FOREGROUND_EXEC_TIMEOUT_SECONDS)
      || !integerIn(value.backgroundExecTimeoutSeconds, MIN_EXEC_TIMEOUT_SECONDS, MAX_BACKGROUND_EXEC_TIMEOUT_SECONDS)
      || !integerIn(value.interactiveSessionLimit, MIN_INTERACTIVE_SESSION_LIMIT, MAX_INTERACTIVE_SESSION_LIMIT)
      || !integerIn(value.archiveSummaryTargetCharacters, MIN_SUMMARY_TARGET_CHARACTERS, MAX_SUMMARY_TARGET_CHARACTERS)
      || !integerIn(value.recentSummaryTargetCharacters, MIN_SUMMARY_TARGET_CHARACTERS, MAX_SUMMARY_TARGET_CHARACTERS)
      || !integerIn(value.taskLedgerMaximumContinuations, 0, MAXIMUM_TASK_LEDGER_CONTINUATIONS)
      || !integerIn(value.goalMaximumFollowUps, 1, MAXIMUM_GOAL_FOLLOW_UPS)
      || !integerIn(value.revision, 0, Number.MAX_SAFE_INTEGER)
      || value.deviceCaptureRetentionDays !== undefined
        && !integerIn(value.deviceCaptureRetentionDays, MIN_DEVICE_CAPTURE_RETENTION_DAYS, MAX_DEVICE_CAPTURE_RETENTION_DAYS)
      || ![value.compactionEnableThinking, value.compactionPromptCaching, value.memoryPromptCaching, value.skillLearningPromptCaching,
        value.taskLedgerEnabled]
        .every((flag) => typeof flag === 'boolean'))
    throw new Error('Runtime settings returned an invalid response.')
  return {
    reservedCompletionTokens: value.reservedCompletionTokens, foregroundExecTimeoutSeconds: value.foregroundExecTimeoutSeconds,
    backgroundExecTimeoutSeconds: value.backgroundExecTimeoutSeconds, interactiveSessionLimit: value.interactiveSessionLimit,
    archiveSummaryTargetCharacters: value.archiveSummaryTargetCharacters,
    recentSummaryTargetCharacters: value.recentSummaryTargetCharacters,
    compactionEnableThinking: value.compactionEnableThinking as boolean,
    compactionPromptCaching: value.compactionPromptCaching as boolean,
    memoryPromptCaching: value.memoryPromptCaching as boolean,
    skillLearningPromptCaching: value.skillLearningPromptCaching as boolean,
    ...(value.deviceCaptureRetentionDays === undefined ? {} : { deviceCaptureRetentionDays: value.deviceCaptureRetentionDays }),
    taskLedgerEnabled: value.taskLedgerEnabled as boolean,
    taskLedgerMaximumContinuations: value.taskLedgerMaximumContinuations,
    goalMaximumFollowUps: value.goalMaximumFollowUps,
    revision: value.revision,
  }
}
