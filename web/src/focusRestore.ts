// Keyboard focus across a request. A control that disables itself while its request runs loses focus to <body>, and the
// browser does not give it back when the control is enabled again: the next Tab then starts from the top of the page.

/**
 * Call before the work starts; call the returned function when it has ended and its state updates are queued. If focus
 * was dropped meanwhile, it returns to the control that had it, or to `fallback()` when that control is gone or still
 * disabled. Focus that moved somewhere by itself (a dialog, an error field) is left where it is.
 */
export function rememberFocus(fallback?: () => HTMLElement | null | undefined): () => void {
  const active = document.activeElement instanceof HTMLElement && document.activeElement !== document.body ? document.activeElement : null
  return () => {
    // After the commit that re-enables the control: a frame, then a task, so a scheduled render has run.
    requestAnimationFrame(() => setTimeout(() => {
      if (document.activeElement !== null && document.activeElement !== document.body) return
      const usable = active !== null && active.isConnected && !(active as HTMLElement & { disabled?: boolean }).disabled
      ;(usable ? active : fallback?.() ?? null)?.focus()
    }, 0))
  }
}
