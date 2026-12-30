// The instance-wide subagent limits (GET/PUT /api/settings/subagents, SubagentSettings.cs; docs/execution.md#subagents).
import { isRecord } from './jsonValues.ts'

export type SubagentSettings = {
  activeChildrenPerAgent: number
  creationsPerRun: number
  activationMinutes: number
  retirementMinutes: number
  waitTimeoutMinutes: number
  maxDepth: number
  activeMembersPerTeam: number
  messagesPerTurn: number
  messagesPerActivation: number
  /** 0 means unlimited; otherwise TEAM_TOKEN_BUDGET_MINIMUM to the limit's maximum. */
  teamTokenBudget: number
  revision: number
}

export type SubagentLimit = Exclude<keyof SubagentSettings, 'revision'>

/** The team token budget's lowest limited value: below it only 0 (unlimited) is valid. */
const TEAM_TOKEN_BUDGET_MINIMUM = 50_000

/**
 * Each limit's label, unit, help and the server's range (SubagentSettings.Ranges): minimum to maximum, and also 0 where
 * zero gives its meaning (a value between them being invalid).
 */
export const subagentLimits: {
  key: SubagentLimit; label: string; unit: string; minimum: number; maximum: number; zero?: 'automatic' | 'unlimited'; help: string
}[] = [
  { key: 'activeChildrenPerAgent', label: 'Active subagents per agent', unit: 'agents', minimum: 1, maximum: 64, zero: 'automatic',
    help: 'Running at once for one parent. 0 means automatic: as many as the provider serves at once. A number lowers that; more are queued and start as places free. Default 0.' },
  { key: 'creationsPerRun', label: 'Subagents created per parent run', unit: 'agents', minimum: 1, maximum: 128,
    help: 'Queued ones included. Default 32.' },
  { key: 'activationMinutes', label: 'Activation time limit', unit: 'min', minimum: 5, maximum: 240,
    help: 'One run of a subagent (its start, or one resumption) is cancelled this long after it starts; waiting in the queue does not count. Default 60.' },
  { key: 'retirementMinutes', label: 'Retire after inactivity', unit: 'min', minimum: 5, maximum: 1440,
    help: 'A finished, failed or cancelled subagent retires this long after its last activity: it can no longer be continued and leaves the team list. Its transcript stays. Default 60.' },
  { key: 'waitTimeoutMinutes', label: 'Longest wait', unit: 'min', minimum: 1, maximum: 1440,
    help: 'The longest timeout of team wait; a subagent waiting for its parent always times out by then. Default 60.' },
  { key: 'maxDepth', label: 'Maximum nesting depth', unit: 'levels', minimum: 1, maximum: 4,
    help: '1 means only the main agent delegates; 2 lets its subagents delegate once more, and so on. Default 1.' },
  { key: 'activeMembersPerTeam', label: 'Active subagents per team', unit: 'agents', minimum: 1, maximum: 64, zero: 'automatic',
    help: 'Running at once in one team, all depths together. 0 means automatic: as many as the provider serves at once. How many a provider serves is under Settings → Providers. Default 0.' },
  { key: 'messagesPerTurn', label: 'Team messages per user turn', unit: 'messages', minimum: 10, maximum: 2000,
    help: 'Messages and board posts the whole team may send during one turn of the main conversation. Default 200.' },
  { key: 'messagesPerActivation', label: 'Messages per subagent run', unit: 'messages', minimum: 1, maximum: 200,
    help: 'Messages and board posts one subagent may send during one run. Default 20.' },
  { key: 'teamTokenBudget', label: 'Team token budget per turn', unit: 'tokens', minimum: TEAM_TOKEN_BUDGET_MINIMUM, maximum: 50_000_000, zero: 'unlimited',
    help: 'Provider input plus output tokens of all subagents during one turn of the main conversation; 0 means unlimited. When it is used up, running subagents are stopped and report it. Default 0.' },
]

const inRange = (limit: typeof subagentLimits[number], value: number): boolean =>
  (limit.zero !== undefined && value === 0) || (value >= limit.minimum && value <= limit.maximum)
const rangeText = (limit: typeof subagentLimits[number]): string => limit.zero
  ? `0 (${limit.zero}) or from ${limit.minimum.toLocaleString('en-US')} to ${limit.maximum.toLocaleString('en-US')}`
  : `from ${limit.minimum} to ${limit.maximum}`

export function decodeSubagentSettings(value: unknown): SubagentSettings {
  if (!isRecord(value) || typeof value.revision !== 'number' || !Number.isSafeInteger(value.revision) || value.revision < 0
    || subagentLimits.some(limit => {
      const item = value[limit.key]
      return typeof item !== 'number' || !Number.isInteger(item) || !inRange(limit, item)
    }))
    throw new Error('The subagent settings response is invalid.')
  return value as SubagentSettings
}

/** The first out-of-range draft value, or null. */
export function subagentSettingsError(draft: Record<SubagentLimit, string>): string | null {
  for (const limit of subagentLimits) {
    const value = Number(draft[limit.key])
    if (!/^\d+$/.test(draft[limit.key]) || !inRange(limit, value)) return `${limit.label} must be a whole number ${rangeText(limit)}.`
  }
  return null
}
