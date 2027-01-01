import { messageSearchPath } from './conversationCreation.ts'

/** `GET /api/conversations/message-search/related`, without the messages already listed (`shown`, their IDs). Its rows are a
 * message search's (decodeMessageSearch). */
export const relatedMessagesPath = (query: string, shown: readonly string[]): string => {
  const [path] = messageSearchPath(query).split('?')
  return `${path}/related?${new URLSearchParams([['q', query.trim()], ...shown.map((id) => ['shown', id])])}`
}
