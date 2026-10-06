type ComposerDrafts = Record<string, string>

export function composerDraft(drafts: ComposerDrafts, conversationId: string | null): string {
  return conversationId && Object.hasOwn(drafts, conversationId) ? drafts[conversationId]! : ''
}

export function setComposerDraft(
  drafts: ComposerDrafts,
  conversationId: string,
  content: string,
): ComposerDrafts {
  return { ...drafts, [conversationId]: content }
}

export function removeComposerDraft(
  drafts: ComposerDrafts,
  conversationId: string,
): ComposerDrafts {
  if (!Object.hasOwn(drafts, conversationId)) return drafts
  const next = { ...drafts }
  delete next[conversationId]
  return next
}
