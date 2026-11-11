// Persisted failure categories, worded for the Memory status page. Every category the server can store has a label
// (wikiMaintenanceLabels.test.ts reads the server sources to keep it so):
// - curation requests: MemoryCuratorWorker.FailureCategory, and "edit_conflict" from ProcessBatchAsync;
// - Dreaming and consolidation runs: MemoryMaintenanceCoordinator.FailureCategory, "dream_chunk_narrowed"
//   (ProcessDreamPageChunkAsync) and "dream_unprocessable" (MemoryMaintenanceStore).
const failureLabels: Readonly<Record<string, string>> = {
  provider_timeout: 'provider timed out',
  provider_transport: 'provider connection failed',
  provider_unavailable: 'provider unavailable',
  provider_failure: 'provider request failed',
  provider_protocol: 'provider returned an invalid response',
  invalid_provider_response: 'provider returned an invalid response',
  context_unavailable: 'provider could not measure or admit the context',
  context_capacity: 'request exceeds the curator context capacity',
  wiki_validation_failed: 'wiki edit failed validation',
  semantic_review_blocked: 'the check of the proposed Wiki change found a problem the curator did not resolve',
  invalid_review_response: 'the check of the proposed Wiki change returned an invalid response',
  edit_conflict: 'the Wiki changed while the request was being curated',
  curation_deferred: 'the curator postponed it because it lacked the context to apply it safely',
  curation_failed: 'curation failed',
  dream_chunk_narrowed: 'a review drew no valid decision and continues in smaller steps',
  dream_unprocessable: 'a message could not be reviewed and was skipped',
  unexpected_failure: 'unexpected failure',
}

/** The categories that have wording here. */
export const labeledMaintenanceFailures: readonly string[] = Object.keys(failureLabels)

/** Human wording for a stored failure category. An unknown category is shown
 * verbatim apart from underscores, so new server codes are never hidden. */
export function maintenanceFailureLabel(category: string): string {
  return Object.hasOwn(failureLabels, category) ? failureLabels[category]! : category.replaceAll('_', ' ')
}

// Failures of the curator provider itself, which the owner can act on in Settings. For a nightly routine,
// provider_unavailable also covers no enabled memory curator provider (MemoryMaintenanceCoordinator.ResolveProviderAsync).
const providerFailures: ReadonlySet<string> = new Set(['provider_timeout', 'provider_transport', 'provider_unavailable', 'provider_failure', 'provider_protocol', 'invalid_provider_response'])

/** What the owner can check for a stored failure category; null when the category is not about the provider. */
export function maintenanceFailureAdvice(category: string): string | null {
  return providerFailures.has(category)
    ? 'An Administrator can check in Settings → Connections that a memory curator provider is set, enabled and answering.'
    : null
}
