// Persisted memory-maintenance and curation failure categories (server:
// MemoryMaintenanceCoordinator.FailureCategory, MemoryCuratorWorker.FailureCategory).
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
  curation_deferred: 'curation deferred',
  curation_failed: 'curation failed',
  unexpected_failure: 'unexpected failure',
}

/** Human wording for a stored failure category. An unknown category is shown
 * verbatim apart from underscores, so new server codes are never hidden. */
export function maintenanceFailureLabel(category: string): string {
  return Object.hasOwn(failureLabels, category) ? failureLabels[category]! : category.replaceAll('_', ' ')
}
