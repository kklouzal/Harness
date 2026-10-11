import { isRecord } from './jsonValues.ts'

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

const nullableText = (value: unknown): value is string | null => value === null || typeof value === 'string' && value.length > 0

/** The preview supplies the expected values of a destructive DELETE, so it must describe
 * the provider that was asked about and carry the server's exact field types. */
export function decodeProviderDeletionPreview(value: unknown, providerId: string): ProviderDeletionPreview {
  if (!isRecord(value) || value.providerId !== providerId || typeof value.providerName !== 'string' || !value.providerName
      || typeof value.conversationCount !== 'number' || !Number.isSafeInteger(value.conversationCount) || value.conversationCount < 0
      || !Array.isArray(value.defaultRoles) || !value.defaultRoles.every((role) => typeof role === 'string' && role.length > 0)
      || typeof value.activeWork !== 'boolean' || !nullableText(value.replacementProviderId)
      || !nullableText(value.replacementProviderName) || !nullableText(value.replacementModel) || !nullableText(value.blocker))
    throw new Error('Provider removal preview is invalid. Refresh providers before removing one.')
  return {
    providerId: value.providerId, providerName: value.providerName, conversationCount: value.conversationCount,
    defaultRoles: [...value.defaultRoles] as string[], activeWork: value.activeWork,
    replacementProviderId: value.replacementProviderId, replacementProviderName: value.replacementProviderName,
    replacementModel: value.replacementModel, blocker: value.blocker,
  }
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

/** What removing the previewed provider does, one paragraph per entry, shown
 * inline before the removal is confirmed. */
export function providerDeletionConsequences(preview: ProviderDeletionPreview): string[] {
  const migration = preview.conversationCount === 0
    ? 'No conversations need to be moved.'
    : `${preview.conversationCount} conversation${preview.conversationCount === 1 ? '' : 's'} will move to the default chat provider “${preview.replacementProviderName}” using model “${preview.replacementModel}”. This includes any affected channel and scheduled-job conversations. Provider-specific reasoning and continuation settings will be reset.`
  return [migration, 'Conversations and historical provider/model attribution will be preserved. The provider will no longer be available for new work.']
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
