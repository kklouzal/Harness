type UsageMessage = {
  runId: string | null
  role: 'user' | 'assistant'
  completionTokens?: number | null
  /** Set on a message that reached the agent during the run. */
  delivered?: object
}

type UsageRun = {
  id: string
  promptTokens: number | null
  completionTokens: number | null
  cachedPromptTokens?: number | null
}

// Equivalent to toLocaleString('en-US'), without constructing a formatter per row and render.
const tokenCountFormat = new Intl.NumberFormat('en-US')

/** Pass runs indexed by ID when labelling many messages per render; an array is searched
 * linearly for each user message. Assistant labels use only their own interval usage.
 */
export function messageUsageLabel(
  message: UsageMessage,
  runs: readonly UsageRun[] | ReadonlyMap<string, UsageRun>,
): string | null {
  if (!message.runId) return null
  const runId = message.runId
  if (message.role === 'assistant')
    return message.completionTokens == null ? null : `${tokenCountFormat.format(message.completionTokens)} TOKENS OUT`
  // The message that started the turn has its total.
  if (message.delivered) return null
  // A turn's input is the sum over its provider calls, each of which sends the context again: most of a long tool
  // turn's count was read from the prompt cache, so the cached share is shown with it.
  const run = 'get' in runs ? runs.get(runId) : runs.find((candidate) => candidate.id === runId)
  if (run?.promptTokens == null) return null
  const cached = run.cachedPromptTokens != null && run.cachedPromptTokens > 0
    ? ` · ${tokenCountFormat.format(run.cachedPromptTokens)} CACHED` : ''
  return `${tokenCountFormat.format(run.promptTokens)} TOKENS IN${cached}`
}
