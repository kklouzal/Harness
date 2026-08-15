export type RunSelection = string | null

export function reconcileRunSelection(selection: RunSelection, runIds: string[]): RunSelection {
  if (selection === null) return null
  return runIds.includes(selection) ? selection : null
}

export function inspectedRunId(selection: RunSelection, runIds: string[]): string | null {
  const reconciled = reconcileRunSelection(selection, runIds)
  return reconciled ?? runIds.at(-1) ?? null
}

export function formatUsage(
  promptTokens: number | null,
  completionTokens: number | null,
  totalTokens: number | null,
): string {
  if (promptTokens === null || completionTokens === null || totalTokens === null) return 'usage unknown'
  const format = (value: number) => value.toLocaleString('en-US')
  return `usage ${format(promptTokens)} in + ${format(completionTokens)} out = ${format(totalTokens)} tokens`
}

export type ConversationUsage = {
  knownRuns: number
  unknownRuns: number
  promptTokens: number
  completionTokens: number
  totalTokens: number
}

export function formatConversationUsage(usage: ConversationUsage): string {
  const format = (value: number) => value.toLocaleString('en-US')
  const totals = usage.knownRuns === 0
    ? 'no known provider token totals'
    : `${format(usage.promptTokens)} in + ${format(usage.completionTokens)} out = ${format(usage.totalTokens)} tokens`
  return `Provider usage · ${totals} · ${format(usage.unknownRuns)} terminal ${usage.unknownRuns === 1 ? 'run' : 'runs'} with unknown usage`
}

export function conversationUsageRefreshKey(runs: Array<{
  id: string
  status: string
  promptTokens: number | null
  completionTokens: number | null
  totalTokens: number | null
}>): string {
  return runs
    .filter((run) => ['succeeded', 'failed', 'cancelled'].includes(run.status))
    .map((run) => `${run.id}:${run.status}:${run.promptTokens ?? 'unknown'}:${run.completionTokens ?? 'unknown'}:${run.totalTokens ?? 'unknown'}`)
    .sort()
    .join('|')
}

export type UsageRequestIdentity = {
  sequence: number
  agentId: string
  conversationId: string
  reload: number
  refreshKey: string
}

export function usageRequestIdentityMatches(expected: UsageRequestIdentity, current: UsageRequestIdentity | null): boolean {
  return current !== null && expected.sequence === current.sequence && expected.agentId === current.agentId &&
    expected.conversationId === current.conversationId && expected.reload === current.reload &&
    expected.refreshKey === current.refreshKey
}

export type UsageDisplayIdentity = Omit<UsageRequestIdentity, 'sequence'>

export function usageDisplayIdentityMatches(
  accepted: UsageRequestIdentity | null,
  current: UsageDisplayIdentity | null,
): boolean {
  return accepted !== null && current !== null && accepted.agentId === current.agentId &&
    accepted.conversationId === current.conversationId && accepted.reload === current.reload &&
    accepted.refreshKey === current.refreshKey
}

export type ToolRequestIdentity = {
  sequence: number
  agentId: string
  conversationId: string
  reload: number
  runId: string
}

export function toolRequestIdentityMatches(
  expected: ToolRequestIdentity,
  current: ToolRequestIdentity | null,
): boolean {
  return current !== null && expected.sequence === current.sequence &&
    expected.agentId === current.agentId &&
    expected.conversationId === current.conversationId &&
    expected.reload === current.reload && expected.runId === current.runId
}
