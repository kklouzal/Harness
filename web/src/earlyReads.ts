import { api } from './appApi.ts'
import { openingPaths } from './conversationPaths.ts'
import type { HistoryFloor } from './historyWindow.ts'
import { sessionTransport, type SessionBinding } from './sessionTransport.ts'

// Reads begun before the view that shows them asks: at the press on a conversation, or while the application is still
// loading. The view takes such a read once, instead of sending its own. A read belongs to the session that began it and
// goes with it; one that nobody takes is dropped after a while, so that no later view shows its old answer.

/** While the application loads, which a slow connection can make long. */
const KEPT_MILLISECONDS = 30_000
/** From a press to its click. A press that ends elsewhere opens nothing. */
const PRESS_KEPT_MILLISECONDS = 2_000

type Request = (path: string, init: RequestInit | undefined, binding: SessionBinding) => Promise<unknown>
type Transport = Pick<typeof sessionTransport, 'current'>

export class EarlyReads {
  private readonly reads = new Map<string, { binding: SessionBinding; reply: Promise<unknown>; drop: () => void }>()
  private readonly transport: Transport
  private readonly request: Request

  constructor(transport: Transport, request: Request) {
    this.transport = transport
    this.request = request
  }

  /** Sends the read now, unless it is on its way already, and returns its reply; null without a session. A failure is
   * not kept: whoever asks sends its own. */
  begin(path: string, keptMilliseconds = KEPT_MILLISECONDS): Promise<unknown> | null {
    const binding = this.transport.current()
    if (!binding) return null
    const begun = this.reads.get(path)
    if (begun?.binding === binding) return begun.reply
    begun?.drop()
    const drop = () => {
      clearTimeout(timer)
      binding.signal.removeEventListener('abort', drop)
      if (this.reads.get(path) === read) this.reads.delete(path)
    }
    const read = { binding, reply: this.request(path, undefined, binding), drop }
    const timer = setTimeout(drop, keptMilliseconds)
    binding.signal.addEventListener('abort', drop, { once: true })
    this.reads.set(path, read)
    read.reply.catch(drop)
    return read.reply
  }

  /** The reply of the read begun for this path, taken by this call; without one, or when it failed, of a new request. */
  readonly read = async <T>(path: string, init?: RequestInit): Promise<T> => {
    const binding = this.transport.current()
    const begun = this.reads.get(path)
    begun?.drop()
    if (begun && begun.binding === binding) {
      const reply = await begun.reply.then((value) => ({ value }), () => null)
      init?.signal?.throwIfAborted()
      if (reply && this.transport.current() === binding) return reply.value as T
    }
    return await this.request(path, init, binding!) as T
  }
}

export const earlyReads = new EarlyReads(sessionTransport, (path, init, binding) => api(path, init, undefined, binding))

/** Every read a conversation waits for when it opens, from the start of the history it held before, if any. */
export function beginConversationReads(conversationId: string, floor?: HistoryFloor, keptMilliseconds?: number): void {
  for (const path of openingPaths(conversationId, floor === undefined ? {} : { from: floor })) earlyReads.begin(path, keptMilliseconds)
}

/** The same at the press on a conversation, whose click opens it. */
export const pressedConversation = (conversationId: string, floor: HistoryFloor | undefined) =>
  beginConversationReads(conversationId, floor, PRESS_KEPT_MILLISECONDS)

/** The press of a mouse's main button comes about 100 ms before its click. A touch may be the start of a scroll. */
export const onMousePress = (press: () => void) => (event: { pointerType: string; button: number }) => {
  if (event.pointerType === 'mouse' && event.button === 0) press()
}
