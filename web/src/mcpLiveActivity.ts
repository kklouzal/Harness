import { createContext, useContext, useSyncExternalStore } from 'react'
import { api } from './appApi.ts'
import { createAnswerExchange } from './answerExchange.ts'
import type { DeviceConfirmation } from './deviceProtections.ts'
import {
  applyMcpToolProgress,
  retainMcpToolProgress,
  type McpElicitation,
  type McpToolProgress,
  type McpToolProgressMap,
} from './mcp.ts'

/**
 * The live activity of one shown conversation: each running MCP tool call's latest progress (`tool-progress`
 * events) and the cards of its snapshot that wait for the user (MCP elicitations, device confirmations).
 * Transcript rows read it per tool execution through `useSyncExternalStore`, so a progress report re-renders
 * only the bubble it belongs to, never the transcript or its owner. Each conversation view (Chat, a subagent's
 * transcript) owns one store.
 */
export type McpLiveStore = {
  answers: ReturnType<typeof createAnswerExchange>
  subscribe: (listener: () => void) => () => void
  progress: (toolExecutionId: string) => McpToolProgress | null
  /** The pending elicitations of a tool execution the transcript shows. */
  elicitations: (toolExecutionId: string) => readonly McpElicitation[]
  /** Pending elicitations whose tool execution the transcript does not show: rendered at the end of the live tail. */
  unhosted: () => readonly McpElicitation[]
  /** The pending device confirmations of a tool execution the transcript shows. */
  deviceConfirmations: (toolExecutionId: string) => readonly DeviceConfirmation[]
  /** Pending device confirmations whose tool execution the transcript does not show. */
  unhostedDeviceConfirmations: () => readonly DeviceConfirmation[]
  applyProgress: (event: McpToolProgress) => void
  /** Drops progress of calls the snapshot shows finished, and of runs no longer active. */
  retainProgress: (tools: readonly { id: string; status: string }[], runs: readonly { id: string; status: string }[]) => void
  /** Reconnect, conversation change: no report survives. */
  clearProgress: () => void
  /** The conversation's pending elicitations and the tool executions its transcript renders, in one commit. */
  setElicitations: (conversationId: string | null, items: readonly McpElicitation[], hostedToolExecutionIds: ReadonlySet<string>) => void
  /** The same for the conversation's pending device confirmations. */
  setDeviceConfirmations: (conversationId: string | null, items: readonly DeviceConfirmation[], hostedToolExecutionIds: ReadonlySet<string>) => void
}

const NONE: readonly never[] = []

/** A card waiting for the user, placed beside the tool call that asked. Its content is immutable while it waits,
 * so snapshots' decoded copies are the same card while its identity and expiry are. */
type PendingCard = { id: string; toolExecutionId: string; expiresAt: string }
type Placement<T extends PendingCard> = { byTool: ReadonlyMap<string, readonly T[]>; unhosted: readonly T[] }

const samePending = (left: readonly PendingCard[], right: readonly PendingCard[]) =>
  left.length === right.length && left.every((item, index) => item.id === right[index]!.id && item.expiresAt === right[index]!.expiresAt)

/** Groups cards by shown tool call, the rest unhosted. Unchanged groups keep their arrays, so their subscribers
 * do not re-render; an unchanged placement is `previous` itself. */
function place<T extends PendingCard>(previous: Placement<T>, items: readonly T[], hosted: ReadonlySet<string>): Placement<T> {
  const nextByTool = new Map<string, T[]>()
  const nextUnhosted: T[] = []
  for (const item of items) {
    if (hosted.has(item.toolExecutionId)) {
      const group = nextByTool.get(item.toolExecutionId)
      if (group) group.push(item)
      else nextByTool.set(item.toolExecutionId, [item])
    } else nextUnhosted.push(item)
  }
  const stable = new Map<string, readonly T[]>()
  for (const [id, group] of nextByTool) {
    const kept = previous.byTool.get(id)
    stable.set(id, kept && samePending(kept, group) ? kept : group)
  }
  const sameUnhosted = samePending(previous.unhosted, nextUnhosted)
  if (sameUnhosted && stable.size === previous.byTool.size && [...stable].every(([id, group]) => previous.byTool.get(id) === group)) return previous
  return { byTool: stable, unhosted: sameUnhosted ? previous.unhosted : nextUnhosted.length === 0 ? NONE : nextUnhosted }
}

export function createMcpLiveStore(request: typeof api = api): McpLiveStore {
  const listeners = new Set<() => void>()
  let progress: McpToolProgressMap = new Map()
  let conversation: string | null = null
  let elicitations: Placement<McpElicitation> = { byTool: new Map(), unhosted: NONE }
  let devices: Placement<DeviceConfirmation> = { byTool: new Map(), unhosted: NONE }
  const notify = () => { for (const listener of [...listeners]) listener() }
  const answers = createAnswerExchange(request, notify)
  // The two kinds of cards arrive in the same snapshot but can be published
  // separately. Never let the other kind retain a previous conversation's ID.
  const changeConversation = (id: string | null) => {
    if (id === conversation) return false
    conversation = id
    elicitations = { byTool: new Map(), unhosted: NONE }
    devices = { byTool: new Map(), unhosted: NONE }
    answers.retain('mcp', null, [])
    answers.retain('device', null, [])
    return true
  }
  const setProgress = (next: McpToolProgressMap) => {
    if (next === progress) return
    progress = next
    notify()
  }
  return {
    answers,
    subscribe: listener => { listeners.add(listener); return () => { listeners.delete(listener) } },
    progress: id => progress.get(id) ?? null,
    elicitations: id => elicitations.byTool.get(id) ?? NONE,
    unhosted: () => elicitations.unhosted,
    deviceConfirmations: id => devices.byTool.get(id) ?? NONE,
    unhostedDeviceConfirmations: () => devices.unhosted,
    applyProgress: event => setProgress(applyMcpToolProgress(progress, event)),
    retainProgress: (tools, runs) => setProgress(retainMcpToolProgress(progress, tools, runs)),
    clearProgress: () => setProgress(progress.size === 0 ? progress : new Map()),
    setElicitations: (conversationId, items, hosted) => {
      const changed = changeConversation(conversationId)
      const next = place(elicitations, items, hosted)
      if (!changed && next === elicitations) return
      answers.retain('mcp', conversationId, items)
      elicitations = next
      notify()
    },
    setDeviceConfirmations: (conversationId, items, hosted) => {
      const changed = changeConversation(conversationId)
      const next = place(devices, items, hosted)
      if (!changed && next === devices) return
      answers.retain('device', conversationId, items)
      devices = next
      notify()
    },
  }
}

export const McpLiveContext = createContext<McpLiveStore | null>(null)

const idle = { subscribe: () => () => {}, progress: () => null, elicitations: () => NONE, unhosted: () => NONE,
  deviceConfirmations: () => NONE, unhostedDeviceConfirmations: () => NONE }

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

export function useDeviceToolConfirmations(toolExecutionId: string): readonly DeviceConfirmation[] {
  const store = useContext(McpLiveContext) ?? idle
  return useSyncExternalStore(store.subscribe, () => store.deviceConfirmations(toolExecutionId))
}

export function useDeviceUnhostedConfirmations(): readonly DeviceConfirmation[] {
  const store = useContext(McpLiveContext) ?? idle
  return useSyncExternalStore(store.subscribe, store.unhostedDeviceConfirmations)
}

/** The tool executions a transcript window renders (non-rewound tool groups): where pending cards are hosted. */
export function hostedToolExecutionIds(rows: readonly { kind: string; tools?: readonly { id: string; rewound?: boolean }[] }[]): ReadonlySet<string> {
  const ids = new Set<string>()
  for (const row of rows)
    if (row.kind === 'tool-group' && row.tools) for (const tool of row.tools) if (tool.rewound !== true) ids.add(tool.id)
  return ids
}
