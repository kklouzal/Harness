import assert from 'node:assert/strict'
import test from 'node:test'
import {
  isProviderMetrics,
  isProviderProgress,
  providerMetricsLabel,
  providerProgressLabel,
  type ProviderMetrics,
} from './providerTelemetry.ts'

const metrics = (): ProviderMetrics => ({
  inputTokens: null,
  cachedInputTokens: null,
  outputTokens: null,
  timeToFirstTokenMilliseconds: 85.2,
  queueTimeMilliseconds: 12.3,
  inputProcessingMilliseconds: null,
  generationMilliseconds: 1240.5,
  meanInterTokenLatencyMilliseconds: 9.1,
  inputTokensPerSecond: null,
  outputTokensPerSecond: null,
  overallOutputTokensPerSecond: 103.2,
})

test('provider-reported final metrics validate and format as latest-call telemetry', () => {
  const value = metrics()
  assert.equal(isProviderMetrics(value), true)
  assert.equal(
    providerMetricsLabel(value),
    'Latest provider call · TTFT 85 ms · queue 12 ms · generation 1.2 s · mean ITL 9 ms · overall 103.2 tok/s',
  )
})

test('provider metrics reject empty, negative, non-finite, and incoherent cache values', () => {
  assert.equal(isProviderMetrics(Object.fromEntries(
    Object.keys(metrics()).map((key) => [key, null]),
  )), false)
  assert.equal(isProviderMetrics({ ...metrics(), queueTimeMilliseconds: -1 }), false)
  assert.equal(isProviderMetrics({ ...metrics(), generationMilliseconds: Number.NaN }), false)
  assert.equal(isProviderMetrics({ ...metrics(), inputTokens: null, cachedInputTokens: 1 }), false)
  assert.equal(isProviderMetrics({ ...metrics(), inputTokens: 2, cachedInputTokens: 3 }), false)
  assert.equal(isProviderMetrics({
    ...metrics(), inputTokens: Number.MAX_SAFE_INTEGER + 1,
  }), false)
})

test('live provider progress is scoped, coherent, and uses only reported values', () => {
  const progress = {
    conversationId: 'conversation-a',
    runId: 'run-a',
    sequence: 2,
    reset: false,
    phase: 'input_processing',
    totalInputTokens: 12000,
    cachedInputTokens: 4000,
    processedInputTokens: 8000,
    elapsedMilliseconds: 1250,
  }
  assert.equal(isProviderProgress(progress, 'conversation-a'), true)
  assert.equal(
    providerProgressLabel(progress),
    'Processing input · 8,000 / 12,000 tokens · 4,000 cached · 1.3 s',
  )
  assert.equal(isProviderProgress({ ...progress, processedInputTokens: 13000 }, 'conversation-a'), false)
  assert.equal(isProviderProgress({
    ...progress, totalInputTokens: Number.MAX_SAFE_INTEGER + 1,
  }, 'conversation-a'), false)
  assert.equal(isProviderProgress(progress, 'conversation-b'), false)
  assert.equal(isProviderProgress({
    conversationId: 'conversation-a', runId: 'run-a', sequence: 0, reset: true,
  }, 'conversation-a'), true)
})
