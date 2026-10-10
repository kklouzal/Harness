type ComposerDrafts = Record<string, string>

export function composerDraft(drafts: ComposerDrafts, conversationId: string | null): string {
  return conversationId && Object.hasOwn(drafts, conversationId) ? drafts[conversationId]! : ''
}

/** An empty draft is stored as no entry, so cleared drafts do not accumulate in session storage.
 * Returns the same object when nothing changes.
 */
export function setComposerDraft(
  drafts: ComposerDrafts,
  conversationId: string,
  content: string,
): ComposerDrafts {
  const present = Object.hasOwn(drafts, conversationId)
  if (content === '') {
    if (!present) return drafts
    const next = { ...drafts }
    delete next[conversationId]
    return next
  }
  if (present && drafts[conversationId] === content) return drafts
  // A computed key in a literal defines an own property, including for '__proto__'.
  return { ...drafts, [conversationId]: content }
}
