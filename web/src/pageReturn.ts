type ReturningPage = Pick<Window, 'addEventListener' | 'removeEventListener'> & { document: Pick<Document, 'hidden' | 'addEventListener' | 'removeEventListener'> }

/** Calls when what the page is connected to may be gone: it is shown again after it was hidden (another app, a locked
 * phone), or the browser is on a network again. The returned function ends it. */
export function onPageReturn(returned: () => void, page: ReturningPage | null = typeof window === 'undefined' ? null : window): () => void {
  if (page === null) return () => undefined
  const shown = () => { if (!page.document.hidden) returned() }
  page.document.addEventListener('visibilitychange', shown)
  page.addEventListener('online', returned)
  return () => {
    page.document.removeEventListener('visibilitychange', shown)
    page.removeEventListener('online', returned)
  }
}
