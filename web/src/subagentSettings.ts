// The instance-wide subagent limits (GET/PUT /api/settings/subagents, SubagentSettings.cs; docs/execution.md#subagents).
import { isRecord } from './jsonValues.ts'

export type SubagentSettings = {
  activeChildrenPerAgent: number
  creationsPerRun: number
  activationMinutes: number
  retirementMinutes: number
  waitTimeoutMinutes: number
  revision: number
}

export type SubagentLimit = Exclude<keyof SubagentSettings, 'revision'>

/** Each limit's label, unit, help and the server's range (SubagentSettings.Ranges). */
export const subagentLimits: { key: SubagentLimit; label: string; unit: string; minimum: number; maximum: number; help: string }[] = [
  { key: 'activeChildrenPerAgent', label: 'Active subagents per agent', unit: 'agents', minimum: 1, maximum: 16,
    help: 'Running at once for one parent; more are queued and start as slots free. Default 4.' },
  { key: 'creationsPerRun', label: 'Subagents created per parent run', unit: 'agents', minimum: 1, maximum: 128,
    help: 'Queued ones included. Default 32.' },
  { key: 'activationMinutes', label: 'Activation time limit', unit: 'min', minimum: 5, maximum: 240,
    help: 'One run of a subagent (its start, or one resumption) is cancelled after this long. Default 60.' },
  { key: 'retirementMinutes', label: 'Retire after inactivity', unit: 'min', minimum: 5, maximum: 1440,
    help: 'A finished, failed or cancelled subagent retires this long after its last activity: it can no longer be continued and leaves the team list. Its transcript stays. Default 60.' },
  { key: 'waitTimeoutMinutes', label: 'Longest wait', unit: 'min', minimum: 1, maximum: 1440,
    help: 'The longest timeout of team wait; a subagent waiting for its parent always times out by then. Default 60.' },
]

export function decodeSubagentSettings(value: unknown): SubagentSettings {
  if (!isRecord(value) || typeof value.revision !== 'number' || !Number.isSafeInteger(value.revision) || value.revision < 0
    || subagentLimits.some(limit => {
      const item = value[limit.key]
      return typeof item !== 'number' || !Number.isInteger(item) || item < limit.minimum || item > limit.maximum
    }))
    throw new Error('The subagent settings response is invalid.')
  return value as SubagentSettings
}

/** The first out-of-range draft value, or null. */
export function subagentSettingsError(draft: Record<SubagentLimit, string>): string | null {
  for (const limit of subagentLimits) {
    const value = Number(draft[limit.key])
    if (!/^\d+$/.test(draft[limit.key]) || value < limit.minimum || value > limit.maximum)
      return `${limit.label} must be a whole number from ${limit.minimum} to ${limit.maximum}.`
  }
  return null
}
