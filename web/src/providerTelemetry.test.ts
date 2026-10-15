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

test('optional client and derived metrics preserve older DTOs and reject invalid present values', () => {
  const keys = ['clientTimeToFirstTokenMilliseconds', 'derivedInputTokensPerSecond', 'derivedOutputTokensPerSecond',
    'inputPreparationMilliseconds']
  assert.equal(isProviderMetrics(metrics()), true)
  assert.equal(isProviderMetrics({ ...metrics(), ...Object.fromEntries(keys.map((key) => [key, null])) }), true)
  for (const key of keys) {
    for (const value of [undefined, -1, Number.NaN, Number.POSITIVE_INFINITY, '1', false]) {
      assert.equal(isProviderMetrics({ ...metrics(), [key]: value }), false, `${key}: ${String(value)}`)
    }
  }
  const empty = Object.fromEntries(Object.keys(metrics()).map((key) => [key, null]))
  assert.equal(isProviderMetrics({ ...empty, clientTimeToFirstTokenMilliseconds: 0 }), true)
  assert.equal(isProviderMetrics({ ...empty, ...Object.fromEntries(keys.map((key) => [key, null])) }), false)
})

test('derived rates require coherent same-call counts and positive phase durations', () => {
  const value = {
    ...metrics(), inputTokens: 100, cachedInputTokens: 20, outputTokens: 40,
    inputProcessingMilliseconds: 400, generationMilliseconds: 2000,
    derivedInputTokensPerSecond: 200, derivedOutputTokensPerSecond: 20,
  }
  assert.equal(isProviderMetrics(value), true)
  for (const field of ['inputTokens', 'cachedInputTokens', 'inputProcessingMilliseconds']) {
    assert.equal(isProviderMetrics({ ...value, [field]: null }), false, field)
  }
  for (const field of ['outputTokens', 'generationMilliseconds']) {
    assert.equal(isProviderMetrics({ ...value, [field]: null }), false, field)
  }
  assert.equal(isProviderMetrics({ ...value, inputProcessingMilliseconds: 0 }), false)
  assert.equal(isProviderMetrics({ ...value, generationMilliseconds: 0 }), false)
  assert.equal(isProviderMetrics({ ...value, cachedInputTokens: 101 }), false)
  assert.equal(isProviderMetrics({ ...value, derivedInputTokensPerSecond: 999 }), false)
  assert.equal(isProviderMetrics({ ...value, derivedOutputTokensPerSecond: 999 }), false)
  assert.equal(isProviderMetrics({ ...value, inputTokens: 0, cachedInputTokens: 0,
    outputTokens: 0, derivedInputTokensPerSecond: 0, derivedOutputTokensPerSecond: 0 }), true)
})

test('derived-value validation preserves serialized doubles with fractional phases and safe large counts', () => {
  for (const [input, cached, output, inputMilliseconds, outputMilliseconds] of [
    [100, 20, 40, 0.3, 2.7],
    [Number.MAX_SAFE_INTEGER, 1, Number.MAX_SAFE_INTEGER, 12.345, 987.654],
    [1, 0, 1, 1e308, 1e308],
  ]) {
    const value = JSON.parse(JSON.stringify({
      ...metrics(), inputTokens: input, cachedInputTokens: cached, outputTokens: output,
      inputProcessingMilliseconds: inputMilliseconds, generationMilliseconds: outputMilliseconds,
      derivedInputTokensPerSecond: (input - cached) * 1000 / inputMilliseconds,
      derivedOutputTokensPerSecond: output * 1000 / outputMilliseconds,
    }))
    assert.equal(isProviderMetrics(value), true)
    assert.equal(isProviderMetrics({ ...value, derivedInputTokensPerSecond: value.derivedInputTokensPerSecond * 2 }), false)
    assert.equal(isProviderMetrics({ ...value, derivedOutputTokensPerSecond: value.derivedOutputTokensPerSecond * 2 }), false)
  }
  assert.equal(isProviderMetrics({ ...metrics(), inputTokens: 1, cachedInputTokens: 0,
    inputProcessingMilliseconds: Number.MIN_VALUE, derivedInputTokensPerSecond: 1 }), false)
  assert.equal(isProviderMetrics({ ...metrics(), outputTokens: 1,
    generationMilliseconds: Number.MIN_VALUE, derivedOutputTokensPerSecond: 1 }), false)
})

test('latest-call label preserves counts and separates native, client, and derived provenance', () => {
  const value = {
    ...metrics(), inputTokens: 100, cachedInputTokens: 20, outputTokens: 40,
    timeToFirstTokenMilliseconds: 10, clientTimeToFirstTokenMilliseconds: 25,
    queueTimeMilliseconds: null, meanInterTokenLatencyMilliseconds: null,
    overallOutputTokensPerSecond: null,
    inputProcessingMilliseconds: 400, generationMilliseconds: 2000,
    inputTokensPerSecond: 17, outputTokensPerSecond: 19,
    derivedInputTokensPerSecond: 200, derivedOutputTokensPerSecond: 20,
  }
  assert.equal(providerMetricsLabel(value),
    'Latest provider call · input 100 tokens · cached 20 tokens · output 40 tokens · TTFT 10 ms · client-observed TTFT 25 ms · input 400 ms · generation 2 s · input 17 tok/s · output 19 tok/s · derived input phase average 200 tok/s · derived output phase average 20 tok/s')
})

test('TensorFold stats v2 latency breakdown labels preparation before queue and input processing', () => {
  const empty = Object.fromEntries(Object.keys(metrics()).map((key) => [key, null])) as ProviderMetrics
  const value = {
    ...empty, timeToFirstTokenMilliseconds: 2500, inputPreparationMilliseconds: 300,
    queueTimeMilliseconds: 1200, inputProcessingMilliseconds: 900,
  }
  assert.equal(isProviderMetrics(value), true)
  assert.equal(isProviderMetrics({ ...empty, inputPreparationMilliseconds: 0 }), true)
  assert.equal(providerMetricsLabel(value),
    'Latest provider call · TTFT 2.5 s · preparation 300 ms · queue 1.2 s · input 900 ms')
})

test('zero telemetry is shown while null and absent optional telemetry is omitted', () => {
  const empty = Object.fromEntries(Object.keys(metrics()).map((key) => [key, null])) as ProviderMetrics
  const value = {
    ...empty, inputTokens: 0, cachedInputTokens: 0, outputTokens: 0,
    inputProcessingMilliseconds: 1, generationMilliseconds: 1,
    clientTimeToFirstTokenMilliseconds: 0, derivedInputTokensPerSecond: 0, derivedOutputTokensPerSecond: 0,
  }
  assert.equal(providerMetricsLabel(value),
    'Latest provider call · input 0 tokens · cached 0 tokens · output 0 tokens · client-observed TTFT 0 ms · input 1 ms · generation 1 ms · derived input phase average 0 tok/s · derived output phase average 0 tok/s')
  assert.equal(providerMetricsLabel({ ...empty, clientTimeToFirstTokenMilliseconds: null,
    derivedInputTokensPerSecond: null, derivedOutputTokensPerSecond: null }), 'Latest provider call')
  assert.equal(providerMetricsLabel(empty), 'Latest provider call')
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
