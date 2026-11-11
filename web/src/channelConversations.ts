// Which of the signed-in Administrator's conversations a channel writes to (GET /api/channel-bindings/conversations),
// so Chat can say that a conversation belongs to a channel and that typing there does not post to it.
import { useEffect, useState } from 'react'
import { pollWhileVisible } from './visiblePolling.ts'

export type ChannelConversation = {
  conversationId: string
  bindingId: string
  bindingName: string
  channelType: string
  channelMode: 'text' | 'voice'
  /** The binding's own conversation, a forum binding's defaults template, or one forum post. */
  kind: 'channel' | 'template' | 'post'
}

const isText = (value: unknown, maximum: number): value is string => typeof value === 'string' && value.length > 0 && value.length <= maximum

export function decodeChannelConversations(value: unknown): ReadonlyMap<string, ChannelConversation> {
  const rows = typeof value === 'object' && value !== null ? (value as { conversations?: unknown }).conversations : null
  if (!Array.isArray(rows) || rows.length > 5_000) throw new Error('Channel conversations are invalid.')
  const result = new Map<string, ChannelConversation>()
  for (const row of rows) {
    const item = row as Record<string, unknown> | null
    if (!item || !isText(item.conversationId, 100) || !isText(item.bindingId, 100) || !isText(item.bindingName, 200)
        || !isText(item.channelType, 100) || (item.channelMode !== 'text' && item.channelMode !== 'voice')
        || (item.kind !== 'channel' && item.kind !== 'template' && item.kind !== 'post'))
      throw new Error('Channel conversations are invalid.')
    result.set(item.conversationId, { conversationId: item.conversationId, bindingId: item.bindingId, bindingName: item.bindingName,
      channelType: item.channelType, channelMode: item.channelMode, kind: item.kind })
  }
  return result
}

const adapterName = (type: string) => type === 'cloak' ? 'Cloak' : type

/** The badge's words: "Cloak voice", "Cloak forum post", "Cloak". */
export const channelConversationBadge = (conversation: ChannelConversation): string => adapterName(conversation.channelType)
  + (conversation.channelMode === 'voice' ? ' voice' : conversation.kind === 'post' ? ' forum post' : conversation.kind === 'template' ? ' forum defaults' : '')

/** What the Chat header says about a channel's conversation. */
export function channelConversationNote(conversation: ChannelConversation): string {
  const where = `${adapterName(conversation.channelType)} · ${conversation.bindingName}`
  if (conversation.kind === 'template') return `${where}: the settings new forum posts start with. No channel messages arrive here.`
  return conversation.channelMode === 'voice'
    ? `${where}: this voice channel’s transcript. What you type here is answered only here, not spoken.`
    : `${where}: this ${conversation.kind === 'post' ? 'forum post' : 'channel'}’s messages. What you type here is answered only here, not in the channel.`
}

const empty: ReadonlyMap<string, ChannelConversation> = new Map()
const REFRESH_MS = 60_000

/** The map, refreshed every minute while the page is visible; empty while disabled, loading or unavailable. */
export function useChannelConversations(enabled: boolean, request: <T>(path: string, init?: RequestInit) => Promise<T>): ReadonlyMap<string, ChannelConversation> {
  const [conversations, setConversations] = useState(empty)
  useEffect(() => {
    if (!enabled) { setConversations(empty); return }
    const controller = new AbortController()
    pollWhileVisible(async () => {
      try {
        const next = decodeChannelConversations(await request<unknown>('/api/channel-bindings/conversations', { signal: controller.signal }))
        if (!controller.signal.aborted) setConversations((current) => sameConversations(current, next) ? current : next)
      } catch {
        // A badge is a convenience: the last reading stays, and the next poll tries again.
      }
    }, () => REFRESH_MS, controller.signal)
    return () => controller.abort()
  }, [enabled, request])
  return conversations
}

function sameConversations(left: ReadonlyMap<string, ChannelConversation>, right: ReadonlyMap<string, ChannelConversation>): boolean {
  if (left.size !== right.size) return false
  for (const [id, value] of right) {
    const other = left.get(id)
    if (!other || other.bindingId !== value.bindingId || other.bindingName !== value.bindingName || other.channelMode !== value.channelMode
        || other.kind !== value.kind || other.channelType !== value.channelType) return false
  }
  return true
}
