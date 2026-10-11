/** One read batch owns its children and the listener linking it to its parent.
 * EventTarget/AbortController cover the declared browser targets; no newer
 * AbortSignal.any capability or unbounded retained parent listeners are needed. */
export function createLinkedReadCancellation(parent: AbortSignal): { controller: AbortController; dispose(): void } {
  const controller = new AbortController()
  const abort = () => { parent.removeEventListener('abort', abort); controller.abort(parent.reason) }
  parent.addEventListener('abort', abort, { once: true })
  if (parent.aborted) abort()
  return {
    controller,
    dispose() { parent.removeEventListener('abort', abort); controller.abort() },
  }
}
