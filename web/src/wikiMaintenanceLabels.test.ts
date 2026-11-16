import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import test from 'node:test'
import { labeledMaintenanceFailures, maintenanceFailureLabel } from './wikiMaintenanceLabels.ts'

test('stored maintenance and curation categories are worded', () => {
  assert.equal(maintenanceFailureLabel('context_unavailable'), 'provider could not measure or admit the context')
  assert.equal(maintenanceFailureLabel('provider_timeout'), 'provider timed out')
  assert.equal(maintenanceFailureLabel('invalid_provider_response'), 'provider returned an invalid response')
})

test('unknown categories stay visible and inherited object keys are not labels', () => {
  assert.equal(maintenanceFailureLabel('future_category'), 'future category')
  assert.equal(maintenanceFailureLabel('constructor'), 'constructor')
  assert.equal(maintenanceFailureLabel('toString'), 'toString')
})

// The server's categories are read from its sources, so a new one cannot ship without wording.
function serverCategories(): string[] {
  const source = (file: string) => readFileSync(new URL(`../../src/Harness.Server/${file}`, import.meta.url), 'utf8')
  const classifier = (text: string) => {
    const start = text.indexOf('internal static string FailureCategory(Exception exception) => exception switch')
    assert.notEqual(start, -1)
    return [...text.slice(start, text.indexOf('};', start)).matchAll(/=> "([a-z_]+)"/g)].map((match) => match[1]!)
  }
  const curator = source('MemoryCuratorWorker.cs'), coordinator = source('MemoryMaintenanceCoordinator.cs'), store = source('MemoryMaintenanceStore.cs')
  const literal = (text: string, pattern: RegExp) => {
    const found = [...text.matchAll(pattern)].map((match) => match[1]!)
    assert.ok(found.length > 0, String(pattern))
    return found
  }
  return [...new Set([
    ...classifier(curator), ...classifier(coordinator),
    ...literal(curator, /ProviderUnavailableCategory = "([a-z_]+)"/g),
    ...literal(curator, /const string category = "([a-z_]+)"/g),
    ...literal(coordinator, /"(dream_[a-z_]+)",\s*cancellationToken/g),
    ...literal(store, /THEN '(dream_[a-z_]+)' END/g),
  ])].sort()
}

test('every failure category the server can store has wording', () => {
  const categories = serverCategories()
  for (const expected of ['provider_unavailable', 'provider_timeout', 'semantic_review_blocked', 'invalid_review_response', 'edit_conflict',
    'provider_transport', 'provider_protocol', 'dream_chunk_narrowed', 'dream_unprocessable'])
    assert.ok(categories.includes(expected), `the server sources no longer name ${expected}`)
  assert.deepEqual(categories.filter((category) => !labeledMaintenanceFailures.includes(category)), [])
  assert.equal(maintenanceFailureLabel('semantic_review_blocked'), 'the check of the proposed Wiki change found a problem the curator did not resolve')
  assert.equal(maintenanceFailureLabel('edit_conflict'), 'the Wiki changed while the request was being curated')
})
