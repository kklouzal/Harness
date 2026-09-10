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

export function messageUsageLabel(message: UsageMessage, runs: UsageRun[]): string | null {
  if (!message.runId) return null
  const tokens = message.role === 'assistant'
    ? message.completionTokens
    : runs.find((candidate) => candidate.id === message.runId)?.promptTokens
  if (tokens == null) return null
  return `${tokens.toLocaleString('en-US')} TOKENS ${message.role === 'user' ? 'IN' : 'OUT'}`
}
