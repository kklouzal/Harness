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
