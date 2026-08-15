export type ChatScrollMetrics = {
  scrollTop: number
  scrollHeight: number
  clientHeight: number
}

export type ChatScrollState = {
  conversationKey: string | null
  bottomLocked: boolean
  lastScrollTop: number
}

export type ChatScrollLayout = {
  state: ChatScrollState
  scrollTop: number | null
}

export const createChatScrollState = (): ChatScrollState => ({
  conversationKey: null,
  bottomLocked: true,
  lastScrollTop: 0,
})

export const bottomScrollTop = ({ scrollHeight, clientHeight }: ChatScrollMetrics): number =>
  Math.max(0, scrollHeight - clientHeight)

export const isFullyScrolledDown = (metrics: ChatScrollMetrics): boolean =>
  metrics.scrollTop >= bottomScrollTop(metrics)

export function updateChatScrollFromUser(
  state: ChatScrollState,
  metrics: ChatScrollMetrics,
): ChatScrollState {
  const movedUp = metrics.scrollTop < state.lastScrollTop
  return {
    ...state,
    bottomLocked: movedUp ? false : isFullyScrolledDown(metrics) || state.bottomLocked,
    lastScrollTop: metrics.scrollTop,
  }
}

export function layoutChatScroll(
  state: ChatScrollState,
  conversationKey: string,
  metrics: ChatScrollMetrics,
): ChatScrollLayout {
  const switchedConversation = state.conversationKey !== conversationKey
  const bottomLocked = switchedConversation || state.bottomLocked
  if (!bottomLocked) {
    return {
      state: { ...state, conversationKey },
      scrollTop: state.lastScrollTop,
    }
  }

  const scrollTop = bottomScrollTop(metrics)
  return {
    state: { conversationKey, bottomLocked: true, lastScrollTop: scrollTop },
    scrollTop,
  }
}
