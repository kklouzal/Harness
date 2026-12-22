import assert from 'node:assert/strict'
import test from 'node:test'
import {
  hasPricedCalls, hasTokenCounts, cachedShare, callStack, chooseBucket, contiguousRuns, emptyTotals, filterCalls, filteredTotals, foldSeries, formatDuration,
  formatRate, formatShare, formatTokens, formatUsd, mergeStats, niceTicks, parsePricingDraft, pricingDraft, providerPricingPath,
  providerSummaries, purposeLabel, purposeRows, rangeOutlivesRawRows, reportProviders, resolveRange, sortUsers, stackExtents, timeTicks,
  tokenStack, totalTokens, uncachedInputTokens, usageReportPath, usageReportQuery, usageUsersPath,
  type UsageCall, type UsageProviderRow, type UsagePurposeRow, type UsageSeriesRow, type UsageTotals, type UsageUserRow,
} from './usage.ts'

const HOUR = 3_600_000
const DAY = 24 * HOUR

const totals = (values: Partial<UsageTotals>): UsageTotals => ({ ...emptyTotals(), ...values })
const stat = (min: number, max: number, mean: number, count: number) => ({ min, max, mean, count })
const row = (bucketStart: string, providerId: string, kind: 'user' | 'system', values: Partial<UsageSeriesRow>): UsageSeriesRow => ({
  ...totals(values), bucketStart, providerId, kind, prefillTps: null, decodeTps: null, ttftMs: null, ...values,
})

test('a preset range ends now; a custom range covers whole local days with both ends included, up to 400 days', () => {
  const now = new Date('2026-12-07T15:30:00Z')
  assert.deepEqual(resolveRange({ kind: 'preset', preset: '24h' }, now), { from: new Date(now.getTime() - DAY), to: now })
  assert.deepEqual(resolveRange({ kind: 'preset', preset: '7d' }, now), { from: new Date(now.getTime() - 7 * DAY), to: now })
  const custom = resolveRange({ kind: 'custom', fromDate: '2026-12-01', toDate: '2026-12-01' }, now)
  assert.ok(!('error' in custom))
  assert.deepEqual(custom, { from: new Date(2026, 11, 1), to: new Date(2026, 11, 2) })
  assert.deepEqual(resolveRange({ kind: 'custom', fromDate: '2026-12-02', toDate: '2026-12-01' }, now), { error: 'The end date is before the start date.' })
  assert.deepEqual(resolveRange({ kind: 'custom', fromDate: '', toDate: '2026-12-01' }, now), { error: 'Choose a start and an end date.' })
  assert.deepEqual(resolveRange({ kind: 'custom', fromDate: '2026-02-30', toDate: '2026-03-01' }, now), { error: 'Choose a start and an end date.' })
  assert.match((resolveRange({ kind: 'custom', fromDate: '2025-01-01', toDate: '2026-12-01' }, now) as { error: string }).error, /at most 400 days/)
  assert.ok(!('error' in resolveRange({ kind: 'custom', fromDate: '2025-11-01', toDate: '2026-11-30' }, now)))
})

test('the chosen bucket is always one the contract allows for the span', () => {
  // The contract: hour buckets only for spans up to 7 days, day buckets up to 400 days, weeks for any span.
  const bucketAllowed = (bucket: string, span: number) => bucket === 'hour' ? span <= 7 * DAY : bucket === 'day' ? span <= 400 * DAY : true
  assert.equal(chooseBucket(DAY), 'hour')
  assert.equal(chooseBucket(7 * DAY), 'day')
  assert.equal(chooseBucket(90 * DAY), 'day')
  assert.equal(chooseBucket(365 * DAY), 'week')
  for (const span of [HOUR, DAY, 3 * DAY, 3 * DAY + 1, 7 * DAY, 30 * DAY, 120 * DAY, 121 * DAY, 365 * DAY, 400 * DAY])
    assert.ok(bucketAllowed(chooseBucket(span), span), `span ${span / DAY} days`)
})

test('report and users queries carry the range, bucket, time zone and the chosen account', () => {
  const range = { from: new Date('2026-11-07T00:00:00Z'), to: new Date('2026-12-07T00:00:00Z') }
  const own = new URLSearchParams(usageReportQuery(range, 'day', 'America/Chicago', { kind: 'self' }))
  assert.deepEqual(Object.fromEntries(own), { from: '2026-11-07T00:00:00.000Z', to: '2026-12-07T00:00:00.000Z', bucket: 'day', tz: 'America/Chicago' })
  assert.equal(new URLSearchParams(usageReportQuery(range, 'week', 'UTC', { kind: 'user', userId: 'u-1' })).get('user'), 'u-1')
  assert.equal(new URLSearchParams(usageReportQuery(range, 'week', 'UTC', { kind: 'harness' })).has('user'), false)
  assert.equal(usageReportPath({ kind: 'self' }), '/api/usage')
  assert.equal(usageReportPath({ kind: 'harness' }), '/api/admin/usage')
  assert.equal(usageReportPath({ kind: 'user', userId: 'u-1' }), '/api/admin/usage')
  assert.equal(usageUsersPath(range), '/api/admin/usage/users?from=2026-11-07T00%3A00%3A00.000Z&to=2026-12-07T00%3A00%3A00.000Z')
  assert.equal(providerPricingPath('a/b'), '/api/providers/a%2Fb/pricing')
})

test('input includes cached and cache-write tokens; uncached input, totals and cached share follow from that', () => {
  const value = totals({ inputTokens: 1000, cachedInputTokens: 600, cacheWriteInputTokens: 100, outputTokens: 50 })
  assert.equal(uncachedInputTokens(value), 300)
  assert.equal(totalTokens(value), 1050)
  assert.equal(cachedShare(value), 0.6)
  assert.equal(cachedShare(totals({})), null)
  const stack = tokenStack(value)
  assert.deepEqual(stack.map((segment) => segment.key), ['uncached', 'cached', 'cacheWrite', 'output'])
  assert.equal(stackExtents(stack).at(-1)!.top, totalTokens(value))
  assert.deepEqual(callStack(totals({ calls: 10, failedCalls: 2, cancelledCalls: 1 })).map((segment) => segment.value), [7, 2, 1])
})

test('merged rate statistics keep both extremes and weight the mean by count', () => {
  assert.deepEqual(mergeStats(stat(10, 20, 15, 1), stat(5, 30, 20, 3)), { min: 5, max: 30, mean: 18.75, count: 4 })
  assert.deepEqual(mergeStats(null, stat(1, 2, 1.5, 2)), stat(1, 2, 1.5, 2))
  assert.equal(mergeStats(null, null), null)
})

const series: UsageSeriesRow[] = [
  row('2026-12-02T00:00:00Z', 'p1', 'user', { calls: 2, inputTokens: 100, outputTokens: 10, costUsd: 0.5, decodeTps: stat(40, 60, 50, 2) }),
  row('2026-12-01T00:00:00Z', 'p1', 'system', { calls: 1, failedCalls: 1, inputTokens: 300, outputTokens: 30, unpricedCalls: 1 }),
  row('2026-12-01T00:00:00Z', 'p2', 'user', { calls: 3, inputTokens: 50, cachedInputTokens: 20, outputTokens: 5, costUsd: 0.25, decodeTps: stat(10, 90, 30, 3) }),
]

test('the sparse series folds into one point per bucket in time order, under the provider and kind filters', () => {
  const all = foldSeries(series, { providerId: null, kind: 'all' })
  assert.deepEqual(all.map((point) => point.start), [Date.parse('2026-12-01T00:00:00Z'), Date.parse('2026-12-02T00:00:00Z')])
  assert.equal(all[0]!.calls, 4)
  assert.equal(all[0]!.inputTokens, 350)
  assert.deepEqual(all[0]!.decodeTps, stat(10, 90, 30, 3))
  const system = foldSeries(series, { providerId: null, kind: 'system' })
  assert.deepEqual(system.map((point) => point.calls), [1])
  const p1User = foldSeries(series, { providerId: 'p1', kind: 'user' })
  assert.deepEqual(p1User.map((point) => point.inputTokens), [100])
  const sum = filteredTotals(series, { providerId: null, kind: 'all' })
  assert.deepEqual({ calls: sum.calls, failed: sum.failedCalls, input: sum.inputTokens, cost: sum.costUsd, unpriced: sum.unpricedCalls },
    { calls: 6, failed: 1, input: 450, cost: 0.75, unpriced: 1 })
  assert.deepEqual(sum.decodeTps, { min: 10, max: 90, mean: 38, count: 5 })
})

test('provider rows follow the kind filter and take names and models from the report', () => {
  const byProvider: UsageProviderRow[] = [
    { ...totals({}), providerId: 'p1', providerName: 'Local', providerType: 'openai', model: 'gemma', prefillTps: null, decodeTps: null, ttftMs: null },
    { ...totals({}), providerId: 'p2', providerName: 'Cloud', providerType: 'claude', model: 'opus', prefillTps: null, decodeTps: null, ttftMs: null },
  ]
  const all = providerSummaries({ series, byProvider }, 'all')
  assert.deepEqual(all.map((item) => [item.providerName, item.calls, item.models]), [['Local', 3, ['gemma']], ['Cloud', 3, ['opus']]])
  const system = providerSummaries({ series, byProvider }, 'system')
  assert.deepEqual(system.map((item) => [item.providerId, item.inputTokens]), [['p1', 300]])
  assert.equal(providerSummaries({ series, byProvider: [] }, 'all')[0]!.providerName, 'Removed provider')
  assert.deepEqual(reportProviders({ byProvider }), [{ id: 'p2', name: 'Cloud' }, { id: 'p1', name: 'Local' }])
})

test('purpose rows and recent calls follow the filters; purposes are labelled per the contract', () => {
  const purposes: UsagePurposeRow[] = [
    { ...totals({ calls: 1, inputTokens: 10 }), purpose: 'chat', kind: 'user' },
    { ...totals({ calls: 1, inputTokens: 90 }), purpose: 'dreaming', kind: 'system' },
  ]
  assert.deepEqual(purposeRows(purposes, 'all').map((item) => item.purpose), ['dreaming', 'chat'])
  assert.deepEqual(purposeRows(purposes, 'user').map((item) => item.purpose), ['chat'])
  assert.equal(purposeLabel('tool_compaction'), 'Tool output compaction')
  assert.equal(purposeLabel('future_purpose'), 'future_purpose')
  const call = (providerId: string, kind: 'user' | 'system') => ({ providerId, kind } as UsageCall)
  assert.deepEqual(filterCalls([call('p1', 'user'), call('p2', 'system')], { providerId: 'p2', kind: 'all' }).map((item) => item.providerId), ['p2'])
})

test('a range reaching past the raw-row retention is recognised', () => {
  const now = new Date('2026-12-07T00:00:00Z')
  assert.equal(rangeOutlivesRawRows({ from: '2026-10-01T00:00:00Z', rawRetentionDays: 90 }, now), false)
  assert.equal(rangeOutlivesRawRows({ from: '2026-09-01T00:00:00Z', rawRetentionDays: 90 }, now), true)
})

test('axis ticks are round, start at zero and reach the maximum', () => {
  assert.deepEqual(niceTicks(0), [0, 1])
  assert.deepEqual(niceTicks(95), [0, 25, 50, 75, 100])
  assert.deepEqual(niceTicks(1_234_567), [0, 500_000, 1_000_000, 1_500_000])
  assert.deepEqual(niceTicks(0.3), [0, 0.1, 0.2, 0.3])
  for (const max of [1, 7, 13, 999, 1e9]) {
    const ticks = niceTicks(max)
    assert.ok(ticks.at(-1)! >= max && ticks.length <= 7, `max ${max}: ${ticks}`)
  }
})

test('time ticks fall on whole local units inside the range, no more than asked for', () => {
  const from = new Date(2026, 10, 1, 13, 20).getTime()
  for (const span of [DAY, 7 * DAY, 90 * DAY, 365 * DAY, 400 * DAY]) {
    const ticks = timeTicks(from, from + span, 6)
    assert.ok(ticks.length >= 2 && ticks.length <= 6, `span ${span / DAY}: ${ticks.length}`)
    assert.ok(ticks.every((tick, index) => tick >= from && tick <= from + span && (index === 0 || tick > ticks[index - 1]!)))
    assert.ok(ticks.every((tick) => new Date(tick).getMinutes() === 0))
  }
  assert.ok(timeTicks(from, from + 90 * DAY, 6).every((tick) => new Date(tick).getHours() === 0))
})

test('runs break where a bucket had no calls, tolerating a daylight-saving hour', () => {
  const points = [0, DAY, 2 * DAY + HOUR, 5 * DAY].map((start) => ({ start }))
  assert.deepEqual(contiguousRuns(points, 'day').map((run) => run.length), [3, 1])
})

test('the accounts table sorts by any column, ties and missing last calls ordered stably', () => {
  const user = (userId: string, displayName: string, values: Partial<UsageUserRow>): UsageUserRow =>
    ({ ...totals({}), userId, displayName, systemCalls: 0, lastCallAt: null, ...values })
  const rows = [user('1', 'Bea', { inputTokens: 10, lastCallAt: '2026-12-01T00:00:00Z' }), user('2', 'Al', { inputTokens: 10 }), user('3', 'Cy', { outputTokens: 50 })]
  assert.deepEqual(sortUsers(rows, 'tokens', true).map((item) => item.displayName), ['Cy', 'Al', 'Bea'])
  assert.deepEqual(sortUsers(rows, 'name', false).map((item) => item.displayName), ['Al', 'Bea', 'Cy'])
  assert.deepEqual(sortUsers(rows, 'last', true).map((item) => item.displayName), ['Bea', 'Al', 'Cy'])
  assert.deepEqual(sortUsers([...rows].reverse(), 'last', true).map(item => item.displayName), ['Bea', 'Al', 'Cy'])
  assert.deepEqual(sortUsers([...rows].reverse(), 'last', false).map(item => item.displayName), ['Al', 'Cy', 'Bea'])
})

test('a measured zero is distinct from no measurements, also with mixed coverage', () => {
  const missing = totals({ calls: 1, uncountedCalls: 1, unpricedCalls: 1 })
  const zero = totals({ calls: 1, inputTokens: 0, outputTokens: 0, costUsd: 0 })
  for (const check of [hasTokenCounts, hasPricedCalls]) {
    assert.equal(check(missing), false)
    assert.equal(check(zero), true)
    assert.equal(check({ ...missing, calls: 2 }), true)
    assert.equal(check(emptyTotals()), false)
  }
})

test('a pricing draft needs every price, each from 0 to 1,000,000 USD per million tokens', () => {
  const draft = pricingDraft({ inputPerMillion: 3, cachedInputPerMillion: 0.3, cacheWriteInputPerMillion: 3.75, outputPerMillion: 15 })
  assert.deepEqual(parsePricingDraft(draft), { pricing: { inputPerMillion: 3, cachedInputPerMillion: 0.3, cacheWriteInputPerMillion: 3.75, outputPerMillion: 15 } })
  assert.deepEqual(parsePricingDraft({ ...draft, outputPerMillion: ' ' }), { error: 'Enter the output price.' })
  assert.deepEqual(parsePricingDraft({ ...draft, inputPerMillion: '-1' }), { error: 'The input price must be between 0 and 1,000,000.' })
  assert.deepEqual(parsePricingDraft({ ...draft, cachedInputPerMillion: '1000001' }), { error: 'The cached input price must be between 0 and 1,000,000.' })
  assert.deepEqual(parsePricingDraft({ ...draft, cacheWriteInputPerMillion: '0' }).hasOwnProperty('pricing'), true)
  assert.deepEqual(pricingDraft(null), { inputPerMillion: '', cachedInputPerMillion: '', cacheWriteInputPerMillion: '', outputPerMillion: '' })
})

test('tokens, money, rates, durations and shares read compactly', () => {
  assert.equal(formatTokens(9999, 'en-US'), '9,999')
  assert.equal(formatTokens(12_900, 'en-US'), '12.9K')
  assert.equal(formatTokens(4_200_000, 'en-US'), '4.2M')
  assert.equal(formatUsd(0, 'en-US'), '$0.00')
  assert.equal(formatUsd(0.001, 'en-US'), '<$0.01')
  assert.equal(formatUsd(12.345, 'en-US'), '$12.35')
  assert.equal(formatUsd(1234.5, 'en-US'), '$1,235')
  assert.equal(formatRate(42.36, 'en-US'), '42.4')
  assert.equal(formatRate(1234.6, 'en-US'), '1,235')
  assert.equal(formatDuration(850, 'en-US'), '850 ms')
  assert.equal(formatDuration(1250, 'en-US'), '1.3 s')
  assert.equal(formatDuration(125_000, 'en-US'), '2 min 5 s')
  for (const [ms, text] of [[999.6, '1 s'], [59_949, '59.9 s'], [59_950, '1 min 0 s'], [119_600, '2 min 0 s']] as const)
    assert.equal(formatDuration(ms, 'en-US'), text)
  assert.equal(formatShare(0.6, 'en-US'), '60%')
  assert.equal(formatShare(0.054, 'en-US'), '5.4%')
  assert.equal(formatShare(null, 'en-US'), '—')
})
