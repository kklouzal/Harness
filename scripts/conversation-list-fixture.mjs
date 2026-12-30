// `GET /api/conversations` as a browser fixture serves it (docs/api.md): pages of chats by newest activity, of all agents or
// of one, and with `ids` the named conversations of any kind, without those that do not exist.
const activity = (conversation) => Date.parse(conversation.lastActivityAt ?? conversation.createdAt ?? '') || Number.NEGATIVE_INFINITY

export function conversationList(url, conversations) {
  const ids = url.searchParams.get('ids')?.split(',')
  if (ids) {
    if (ids.length > 50) throw new Error('The App asked for more than 50 conversations at once.')
    return { conversations: conversations.filter((conversation) => ids.includes(conversation.id)), nextCursor: null }
  }
  const agentId = url.searchParams.get('agentId'), limit = Number(url.searchParams.get('limit') ?? 50)
  const chats = conversations
    .filter((conversation) => !conversation.projectId && !conversation.parentConversationId && !conversation.cronJobId && (agentId === null || conversation.agentId === agentId))
    .sort((left, right) => activity(right) - activity(left) || (left.id < right.id ? 1 : -1))
  const before = url.searchParams.get('before')
  const start = before === null ? 0 : chats.findIndex((conversation) => conversation.id === before) + 1
  const page = chats.slice(start, start + limit)
  return { conversations: page, nextCursor: start + limit < chats.length ? page.at(-1).id : null }
}
