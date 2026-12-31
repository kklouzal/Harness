import type { Message } from './appTypes.ts'
import type { QueuedTurn } from './composerQueue.ts'

/** The message this page is sending as the next turn (dispatchQueuedHead), and the newest one there was when it did. */
export type SendingMessage = { turnId: string; newestMessageId: string | null }

/** The turn while the server has not accepted or refused it: it stands at the end of the transcript, marked as sending. */
export const sendingTurn = (sending: SendingMessage | null, queue: readonly QueuedTurn[]): QueuedTurn | null =>
  sending && queue.find((turn) => turn.id === sending.turnId && turn.phase === 'dispatching') || null

/** Whether the live state brought the accepted message before the server's answer to the request that sent it. */
export function hasArrived(turn: QueuedTurn, sending: SendingMessage, messages: readonly Message[]): boolean {
  const newest = messages.findIndex((message) => message.id === sending.newestMessageId)
  // Without the row it was sent after, an equal message from before cannot be told from it: it still waits.
  if (newest < 0 && sending.newestMessageId !== null) return false
  return messages.slice(newest + 1).some((message) => message.role === 'user' && message.content === turn.content)
}
