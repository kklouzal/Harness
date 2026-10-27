import { createContext, useContext, useSyncExternalStore } from 'react'
import { api } from './appApi.ts'
import {
  applyMcpToolProgress,
  retainMcpToolProgress,
  type McpElicitation,
  type McpToolProgress,
  type McpToolProgressMap,
} from './mcp.ts'

/**
 * The live MCP activity of one shown conversation: each running tool call's latest progress (`tool-progress`
 * events) and the pending elicitations of its snapshot. Transcript rows read it per tool execution through
 * `useSyncExternalStore`, so a progress report re-renders only the bubble it belongs to, never the transcript
 * or its owner. Each conversation view (Chat, a subagent's transcript) owns one store.
 */
export type McpLiveStore = {
  subscribe: (listener: () => void) => () => void
  progress: (toolExecutionId: string) => McpToolProgress | null
  /** The pending elicitations of a tool execution the transcript shows. */
  elicitations: (toolExecutionId: string) => readonly McpElicitation[]
  /** Pending elicitations whose tool execution the transcript does not show: rendered at the end of the live tail. */
  unhosted: () => readonly McpElicitation[]
  /** The conversation the elicitations belong to (answers are posted to it). */
  conversationId: () => string | null
  request: typeof api
  applyProgress: (event: McpToolProgress) => void
  /** Drops progress of calls the snapshot shows finished, and of runs no longer active. */
  retainProgress: (tools: readonly { id: string; status: string }[], runs: readonly { id: string; status: string }[]) => void
  /** Reconnect, conversation change: no report survives. */
  clearProgress: () => void
  /** The conversation's pending elicitations and the tool executions its transcript renders, in one commit. */
  setElicitations: (conversationId: string | null, items: readonly McpElicitation[], hostedToolExecutionIds: ReadonlySet<string>) => void
}

const NONE: readonly McpElicitation[] = []

export function createMcpLiveStore(request: typeof api = api): McpLiveStore {
  const listeners = new Set<() => void>()
  let progress: McpToolProgressMap = new Map()
  let conversation: string | null = null
  let byTool = new Map<string, readonly McpElicitation[]>()
  let unhosted: readonly McpElicitation[] = NONE
  const notify = () => { for (const listener of [...listeners]) listener() }
  const setProgress = (next: McpToolProgressMap) => {
    if (next === progress) return
    progress = next
    notify()
  }
  return {
    subscribe: listener => { listeners.add(listener); return () => { listeners.delete(listener) } },
    progress: id => progress.get(id) ?? null,
    elicitations: id => byTool.get(id) ?? NONE,
    unhosted: () => unhosted,
    conversationId: () => conversation,
    request,
    applyProgress: event => setProgress(applyMcpToolProgress(progress, event)),
    retainProgress: (tools, runs) => setProgress(retainMcpToolProgress(progress, tools, runs)),
    clearProgress: () => setProgress(progress.size === 0 ? progress : new Map()),
    setElicitations: (conversationId, items, hosted) => {
      // Unchanged groups keep their arrays, so their subscribers do not re-render.
      const nextByTool = new Map<string, McpElicitation[]>()
      const nextUnhosted: McpElicitation[] = []
      for (const item of items) {
        if (hosted.has(item.toolExecutionId)) {
          const group = nextByTool.get(item.toolExecutionId)
          if (group) group.push(item)
          else nextByTool.set(item.toolExecutionId, [item])
        } else nextUnhosted.push(item)
      }
      const same = (left: readonly McpElicitation[], right: readonly McpElicitation[]) =>
        left.length === right.length && left.every((item, index) => sameElicitation(item, right[index]!))
      const stable = new Map<string, readonly McpElicitation[]>()
      for (const [id, group] of nextByTool) {
        const previous = byTool.get(id)
        stable.set(id, previous && same(previous, group) ? previous : group)
      }
      const changed = conversation !== conversationId || stable.size !== byTool.size
        || [...stable].some(([id, group]) => byTool.get(id) !== group) || !same(unhosted, nextUnhosted)
      if (!changed) return
      conversation = conversationId
      byTool = stable
      unhosted = same(unhosted, nextUnhosted) ? unhosted : nextUnhosted.length === 0 ? NONE : nextUnhosted
      notify()
    },
  }
}

/** Snapshots carry decoded copies; a request is the same while its identity and expiry are (its content is immutable). */
const sameElicitation = (left: McpElicitation, right: McpElicitation) => left.id === right.id && left.expiresAt === right.expiresAt

export const McpLiveContext = createContext<McpLiveStore | null>(null)

const idle = { subscribe: () => () => {}, progress: () => null, elicitations: () => NONE, unhosted: () => NONE }

/** The latest progress of a tool execution, or null (also outside a live conversation view). */
export function useMcpToolProgress(toolExecutionId: string): McpToolProgress | null {
  const store = useContext(McpLiveContext) ?? idle
  return useSyncExternalStore(store.subscribe, () => store.progress(toolExecutionId))
}

export function useMcpToolElicitations(toolExecutionId: string): readonly McpElicitation[] {
  const store = useContext(McpLiveContext) ?? idle
  return useSyncExternalStore(store.subscribe, () => store.elicitations(toolExecutionId))
}

export function useMcpUnhostedElicitations(): readonly McpElicitation[] {
  const store = useContext(McpLiveContext) ?? idle
  return useSyncExternalStore(store.subscribe, store.unhosted)
}

/** The tool executions a transcript window renders (non-rewound tool groups): where elicitation cards are hosted. */
export function hostedToolExecutionIds(rows: readonly { kind: string; tools?: readonly { id: string; rewound?: boolean }[] }[]): ReadonlySet<string> {
  const ids = new Set<string>()
  for (const row of rows)
    if (row.kind === 'tool-group' && row.tools) for (const tool of row.tools) if (tool.rewound !== true) ids.add(tool.id)
  return ids
}
