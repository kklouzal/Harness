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

type ChatScrollTarget = {
  scrollTop: number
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

export const shouldForceChatScrollAfterSubmit = (content: string): boolean =>
  content.trim().length > 0

export function applyChatScrollLayout(
  layout: ChatScrollLayout,
  target: ChatScrollTarget,
): ChatScrollState {
  if (layout.scrollTop === null) return layout.state
  if (target.scrollTop !== layout.scrollTop) target.scrollTop = layout.scrollTop
  return { ...layout.state, lastScrollTop: target.scrollTop }
}

// A streamed React commit can run after scrollTop changes but before its scroll event fires.
const hasUnrecordedUpwardScroll = (
  state: ChatScrollState,
  metrics: ChatScrollMetrics,
): boolean =>
  state.bottomLocked
  && metrics.scrollTop < state.lastScrollTop
  && bottomScrollTop(metrics) >= state.lastScrollTop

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

export function forceChatScrollToBottom(
  state: ChatScrollState,
  conversationKey: string,
  metrics: ChatScrollMetrics,
): ChatScrollLayout {
  const scrollTop = bottomScrollTop(metrics)
  return {
    state: { ...state, conversationKey, bottomLocked: true, lastScrollTop: scrollTop },
    scrollTop,
  }
}

export function layoutChatScroll(
  state: ChatScrollState,
  conversationKey: string,
  metrics: ChatScrollMetrics,
  userScrollPending = true,
): ChatScrollLayout {
  const switchedConversation = state.conversationKey !== conversationKey
  if (userScrollPending && !switchedConversation && hasUnrecordedUpwardScroll(state, metrics)) {
    return {
      state: {
        ...state,
        conversationKey,
        bottomLocked: false,
        lastScrollTop: metrics.scrollTop,
      },
      scrollTop: null,
    }
  }

  if (!switchedConversation && !state.bottomLocked) {
    return {
      state: { ...state, conversationKey },
      scrollTop: state.lastScrollTop,
    }
  }

  return forceChatScrollToBottom(state, conversationKey, metrics)
}
