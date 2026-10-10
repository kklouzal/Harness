type UsageMessage = {
  runId: string | null
  role: 'user' | 'assistant'
  completionTokens?: number | null
}

type UsageRun = {
  id: string
  promptTokens: number | null
  completionTokens: number | null
}

/** Pass runs indexed by ID when labelling many messages per render; an array is searched
 * linearly for each user message. Assistant labels use only their own interval usage.
 */
export function messageUsageLabel(
  message: UsageMessage,
  runs: readonly UsageRun[] | ReadonlyMap<string, UsageRun>,
): string | null {
  if (!message.runId) return null
  const runId = message.runId
  const tokens = message.role === 'assistant'
    ? message.completionTokens
    : ('get' in runs ? runs.get(runId) : runs.find((candidate) => candidate.id === runId))?.promptTokens
  if (tokens == null) return null
  return `${tokens.toLocaleString('en-US')} TOKENS ${message.role === 'user' ? 'IN' : 'OUT'}`
}
