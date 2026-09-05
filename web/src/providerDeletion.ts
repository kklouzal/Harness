export type ProviderDeletionPreview = {
  providerId: string
  providerName: string
  conversationCount: number
  defaultRoles: string[]
  activeWork: boolean
  replacementProviderId: string | null
  replacementProviderName: string | null
  replacementModel: string | null
  blocker: string | null
}

export function providerDeletionBlocker(preview: ProviderDeletionPreview): string | null {
  if (preview.blocker) return preview.blocker
  if (preview.defaultRoles.length > 0) return `Choose a replacement for these default roles first: ${preview.defaultRoles.join(', ')}.`
  if (preview.activeWork) return 'Wait for queued or running work to finish before removing this provider.'
  if (preview.conversationCount > 0 && (!preview.replacementProviderId || !preview.replacementProviderName || !preview.replacementModel)) {
    return 'Configure an enabled default chat provider and model before removing this provider.'
  }
  return null
}

export function providerDeletionConfirmation(preview: ProviderDeletionPreview): string {
  const migration = preview.conversationCount === 0
    ? 'No conversations need to be moved.'
    : `${preview.conversationCount} conversation${preview.conversationCount === 1 ? '' : 's'} will move to the default chat provider “${preview.replacementProviderName}” using model “${preview.replacementModel}”. This includes any affected channel and scheduled-job conversations. Provider-specific reasoning and continuation settings will be reset.`
  return `Remove provider “${preview.providerName}”?\n\n${migration}\n\nConversations and historical provider/model attribution will be preserved. The provider will no longer be available for new work.\n\nThis cannot be undone.`
}

export function providerDeletionPath(preview: ProviderDeletionPreview): string {
  const query = new URLSearchParams({ expectedConversationCount: String(preview.conversationCount) })
  if (preview.conversationCount > 0) {
    if (!preview.replacementProviderId || !preview.replacementModel) {
      throw new Error('Provider removal requires a replacement provider and model.')
    }
    query.set('expectedReplacementProviderId', preview.replacementProviderId)
    query.set('expectedReplacementModel', preview.replacementModel)
  }
  return `/api/providers/${encodeURIComponent(preview.providerId)}?${query}`
}
