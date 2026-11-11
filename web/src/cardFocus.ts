import { useLayoutEffect, type RefObject } from 'react'

// A card that waits for the user (a device approval, an MCP request) leaves the transcript once it is settled. If it
// held keyboard focus then, focus would fall to the page body and the next Tab would start from the top of the page.

/** Where focus goes when a card that held it leaves: the next card still waiting for an answer, else the message box. */
export function focusTargetAfterCard(root: Pick<Document, 'querySelector' | 'querySelectorAll'>, leaving: Element | null): HTMLElement | null {
  for (const card of root.querySelectorAll<HTMLElement>('.device-confirmation-card:not(.settled), .mcp-elicitation-card:not(.settled)'))
    if (card !== leaving && !(leaving?.contains(card))) return card
  return root.querySelector<HTMLElement>('#message')
}

/** Hands focus on when the card unmounts while focus is inside it. Focus the user had moved elsewhere is left alone. */
export function useFocusHandoffOnUnmount(card: RefObject<HTMLElement | null>): void {
  useLayoutEffect(() => () => {
    const leaving = card.current
    if (!leaving || !(document.activeElement === leaving || leaving.contains(document.activeElement))) return
    // After this commit has removed the card: the target must still be there, and focus must really have been lost.
    queueMicrotask(() => {
      if (document.activeElement !== null && document.activeElement !== document.body && document.contains(document.activeElement)) return
      focusTargetAfterCard(document, leaving)?.focus({ preventScroll: true })
    })
  }, [card])
}
