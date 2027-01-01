import { listedChats, type ListedConversation } from './chatSelection.ts'
import { conversationIdsPath, conversationPagePath, CONVERSATION_PAGE } from './conversationPaths.ts'
import { beginConversationReads, earlyReads } from './earlyReads.ts'
import { isRecord } from './jsonValues.ts'
import { hasOwnOrder } from './listOrder.ts'
import { viewFromRouteHash } from './viewRoute.ts'
import { readWorkspaceNavigation, WORKSPACE_NAVIGATION_KEY, type WorkspaceNavigation } from './workspaceNavigation.ts'

/**
 * Asks for what the application reads first as soon as the session is known, beside the workspace's own answer and while
 * the application's code may still be loading: the agents, the conversation list and, when Chat is what opens, the
 * conversation it opens with (App: the linked one, else the one this tab showed last, else the first chat of the list). The
 * application takes each answer with its own read (earlyReads.ts); one that it does not ask for shows nothing.
 */
export function beginStartupReads(userId: string, page: { location: Pick<Location, 'search' | 'hash'>; sessionStorage: Storage }): void {
  earlyReads.begin('/api/agents')
  const list = earlyReads.begin(conversationPagePath({ limit: CONVERSATION_PAGE }))
  const linked = new URLSearchParams(page.location.search).get('conversation')
  const navigation = savedNavigation(userId, page)
  const opened = linked || navigation?.conversationId
  if (opened) earlyReads.begin(conversationIdsPath([opened]))
  if (!linked && (viewFromRouteHash(page.location.hash) ?? navigation?.view ?? 'chat') !== 'chat') return
  if (opened) beginConversationReads(opened)
  else list?.then((value) => {
    const chats = isRecord(value) && Array.isArray(value.conversations) ? value.conversations as ListedConversation[] : []
    const first = listedChats(chats, null, null, hasOwnOrder(chats))[0]
    if (first) beginConversationReads(first.id)
  }).catch(() => undefined)
}

/** The place this tab was left in. Its key names the instance too, which only the workspace's answer tells. */
function savedNavigation(userId: string, page: { sessionStorage: Storage }): WorkspaceNavigation | null {
  try {
    const { sessionStorage } = page
    for (let index = 0; index < sessionStorage.length; index += 1) {
      const key = sessionStorage.key(index)!
      if (key.endsWith(`:${userId}:${WORKSPACE_NAVIGATION_KEY}`)) return readWorkspaceNavigation({ getItem: () => sessionStorage.getItem(key) })
    }
  } catch { /* Blocked storage holds no place. */ }
  return null
}
