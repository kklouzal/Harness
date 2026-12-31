/**
 * Harness Companion's own window (src/Harness.Companion/crates/chat) shows this app and says so in its user agent. The page cannot
 * call the companion. The companion reads the open conversation from the address, and asks for another one with an event.
 */
export const inCompanionWindow = /\bHarnessCompanion\//.test(globalThis.navigator?.userAgent ?? '')

/** The address' query while a conversation is shown, so that the window opens there again after an update. */
export function companionSearch(conversationId: string | null): string {
  return conversationId === null ? '' : `?${new URLSearchParams({ conversation: conversationId })}`
}

/** A notification the person clicked. Cancelling the event answers that it is handled; the companion loads the address otherwise. */
export function followCompanionWindow(target: EventTarget, open: (conversationId: string) => void): () => void {
  const receive = (event: Event) => {
    const conversationId = (event as CustomEvent<unknown>).detail
    if (typeof conversationId !== 'string') return
    event.preventDefault()
    open(conversationId)
  }
  target.addEventListener('harness-open-conversation', receive)
  return () => target.removeEventListener('harness-open-conversation', receive)
}
