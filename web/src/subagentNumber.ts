// The user's number of subagents (SubagentNumber on the server): how many may be at work at the same time below a
// conversation's main agent. An agent has one; a conversation has its own, or null while its agent's applies.
export const SUBAGENTS_AUTOMATIC = -1
export const SUBAGENTS_MAX = 32

export function isSubagentNumber(value: unknown): value is number {
  return typeof value === 'number' && Number.isSafeInteger(value) && value >= SUBAGENTS_AUTOMATIC && value <= SUBAGENTS_MAX
}

export const subagentNumberLabel = (number: number): string =>
  number === SUBAGENTS_AUTOMATIC ? 'Automatic' : number === 0 ? 'None' : String(number)

export type SubagentNumberOption = { value: string; label: string }

/** The choices of a number field. With the agent's own number the first one is to follow it, which null stands for. */
export function subagentNumberOptions(agentNumber?: number): SubagentNumberOption[] {
  const numbers = Array.from({ length: SUBAGENTS_MAX - SUBAGENTS_AUTOMATIC + 1 }, (_, index) => index + SUBAGENTS_AUTOMATIC)
    .map((number) => ({ value: String(number), label: subagentNumberLabel(number) }))
  return agentNumber === undefined ? numbers : [{ value: '', label: `${subagentNumberLabel(agentNumber)} (agent)` }, ...numbers]
}

export const subagentNumberFromOption = (value: string): number | null => value === '' ? null : Number(value)
