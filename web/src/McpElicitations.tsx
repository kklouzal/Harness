import { lazy } from 'react'
import type { McpElicitation } from './mcp.ts'
import { useMcpToolElicitations, useMcpUnhostedElicitations } from './mcpLiveActivity.ts'
import { LazyView } from './ViewLoading.tsx'

// The card loads with the first pending request: most transcripts never show one.
const McpElicitationCard = lazy(() => import('./McpElicitationCard.tsx').then(module => ({ default: module.McpElicitationCard })))

function Cards({ items }: { items: readonly McpElicitation[] }) {
  if (items.length === 0) return null
  return <LazyView label="MCP request">{items.map(item => <McpElicitationCard elicitation={item} key={item.id} />)}</LazyView>
}

/** The pending elicitations of one tool execution the transcript shows, beside its tool group. */
export function McpToolElicitations({ toolExecutionId }: { toolExecutionId: string }) {
  return <Cards items={useMcpToolElicitations(toolExecutionId)} />
}

/** Pending elicitations whose tool execution is not in the shown transcript: at the end of the live tail. */
export function McpUnhostedElicitations() {
  return <Cards items={useMcpUnhostedElicitations()} />
}
