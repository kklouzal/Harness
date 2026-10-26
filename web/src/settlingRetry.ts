import { ApiError } from './appApi.ts'

/** How often, and how far apart, a request refused as `turn_settling` is sent again. */
export const SETTLING_RETRIES = 5
export const SETTLING_RETRY_DELAY_MS = 500

/** The server's 409 for a rewind, redo or edit-and-resend sent while the last run is still making its turn commit. */
export const isSettlingRefusal = (failure: unknown): failure is ApiError =>
  failure instanceof ApiError && failure.status === 409 && failure.code === 'turn_settling'

/**
 * Sends `send` and, while the server answers `409 turn_settling` (docs/api.md: the conversation's
 * last turn is still committing, usually well under a second), sends it again up to
 * {@link SETTLING_RETRIES} times, {@link SETTLING_RETRY_DELAY_MS} apart. Any other outcome, the
 * last refusal, or the refusal current when `signal` aborts (unmount or navigation) is the
 * result. Only the waits are abortable: a request already sent is never cancelled, since its
 * effect on the server would then be unknown.
 */
export async function retryWhileSettling<T>(
  send: () => Promise<T>,
  signal: AbortSignal,
  retries = SETTLING_RETRIES,
  delayMs = SETTLING_RETRY_DELAY_MS,
): Promise<T> {
  for (let attempt = 0; ; attempt++) {
    try {
      return await send()
    } catch (failure) {
      if (!isSettlingRefusal(failure) || attempt >= retries || !await wait(delayMs, signal)) throw failure
    }
  }
}

/** False when `signal` aborted before (or while) waiting. */
function wait(delayMs: number, signal: AbortSignal): Promise<boolean> {
  if (signal.aborted) return Promise.resolve(false)
  return new Promise((resolve) => {
    const finish = (elapsed: boolean) => {
      clearTimeout(timer)
      signal.removeEventListener('abort', aborted)
      resolve(elapsed)
    }
    const aborted = () => finish(false)
    const timer = setTimeout(() => finish(true), delayMs)
    signal.addEventListener('abort', aborted, { once: true })
  })
}
