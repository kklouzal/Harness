// The bounded attention page (`GET /api/notifications/state/v2`) a browser fixture serves for
// its retained questions and the conversations with device confirmations waiting (each
// { conversationId, agentId, conversationTitle, agentName, count, createdAt, expiresAt }),
// answering exactly the conversation the App requested, and the failed memory requests
// (each { id, agentId, agentName, action, snippet, truncated, failedAt }).
export function attentionPage(url, questions = [], approvals = [], memoryRequests = []) {
  const conversationId = url.searchParams.get('conversationId')
  if (questions.length > 50 || approvals.length > 50 || memoryRequests.length > 50) throw new Error('The attention fixture serves one page.')
  return {
    protocol: 'attention-pages-v1', totalCount: questions.length, pendingQuestions: questions,
    previousCursor: null, nextCursor: null,
    pendingConversationIds: [...new Set(questions.map((question) => question.conversationId))],
    selected: conversationId === null ? null : {
      conversationId, pendingQuestions: questions.filter((question) => question.conversationId === conversationId),
    },
    deviceConfirmations: { totalCount: approvals.reduce((sum, item) => sum + item.count, 0), conversations: approvals },
    memoryRequests: { totalCount: memoryRequests.length, requests: memoryRequests },
  }
}

