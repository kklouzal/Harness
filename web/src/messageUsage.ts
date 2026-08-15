export type UsageMessage = {
  runId: string | null
  role: 'user' | 'assistant'
}

export type UsageRun = {
  id: string
  promptTokens: number | null
  completionTokens: number | null
}

export function messageUsageLabel(message: UsageMessage, runs: UsageRun[]): string | null {
  if (!message.runId) return null
  const run = runs.find((candidate) => candidate.id === message.runId)
  if (!run) return null
  const tokens = message.role === 'user' ? run.promptTokens : run.completionTokens
  if (tokens === null) return null
  return `${tokens.toLocaleString('en-US')} TOKENS ${message.role === 'user' ? 'IN' : 'OUT'}`
}
