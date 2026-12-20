// The Usage view: provider calls made for an account, their tokens, speed, failures and estimated cost over time, split
// into the account's own work and the background work Harness does for it (System). Administrators also see every
// account's totals and the whole Harness.
import { useCallback, useEffect, useId, useMemo, useRef, useState, type ReactNode } from 'react'
import { SettingsDirtyContext, useReportUnsavedChanges } from './settingsDirty.ts'
import { useDiscardConfirmation, useLeaveGuard } from './DiscardChangesDialog.tsx'
import { api, failureText, jsonRequest } from './appApi.ts'
import {
  FormStatus, SegmentedControl, WorkspaceBody, WorkspaceContent, WorkspaceEmptyState, WorkspaceFrame, WorkspaceHeader, WorkspaceRail,
  WorkspaceSurfaceHeader, type FormStatusValue,
} from './AppPrimitives.tsx'
import { workspaceClasses } from './viewArchitecture.ts'
import { formatDateTime } from './dateTime.ts'
import { RangeBandChart, StackedColumnChart, type ChartSeries } from './UsageCharts.tsx'
import {
  cachedShare, callStack, chooseBucket, filterCalls, filteredTotals, foldSeries, formatCount, formatDuration, formatPrice, formatRate,
  formatShare, formatTokens, formatUsd, parsePricingDraft, pricingDraft, pricingFields, providerPricingPath, providerSummaries,
  purposeLabel, purposeRows, rangeOutlivesRawRows, rangePresets, reportProviders, resolveRange, sortUsers, tokenStack, totalTokens,
  uncachedInputTokens, usageReportPath, usageReportQuery, usageUsersPath,
  type KindFilter, type PricingDraft, type ProviderPricingRow, type RangePresetId, type UsageFilter, type UsageRangeChoice, type UsageReport,
  type UsageScope, type UsageStat, type UsageSubject, type UsageUserRow, type UserSortKey,
} from './usage.ts'

type Pane = { kind: 'self' } | { kind: 'users' } | { kind: 'user'; userId: string } | { kind: 'harness' }

const series = (slot: number): string => `var(--usage-series-${slot})`
const tokenSeries: ChartSeries[] = [
  { key: 'uncached', label: 'Input (uncached)', color: series(1) },
  { key: 'cached', label: 'Cached input', color: series(2) },
  { key: 'cacheWrite', label: 'Cache write', color: series(3) },
  { key: 'output', label: 'Output', color: series(4) },
]
const callSeries: ChartSeries[] = [
  { key: 'succeeded', label: 'Succeeded', color: series(1) },
  { key: 'failed', label: 'Failed', color: series(2) },
  { key: 'cancelled', label: 'Cancelled', color: series(3) },
]
const costSeries: ChartSeries[] = [{ key: 'cost', label: 'Estimated cost', color: series(1) }]

const timeZone = Intl.DateTimeFormat().resolvedOptions().timeZone
/** A local calendar date as an <input type="date"> value, `daysAgo` days before today. */
const localDate = (daysAgo = 0): string => {
  const date = new Date()
  date.setDate(date.getDate() - daysAgo)
  return `${date.getFullYear()}-${String(date.getMonth() + 1).padStart(2, '0')}-${String(date.getDate()).padStart(2, '0')}`
}

/** What the subject's own work is called: "You" in one's own report. */
function ownWorkLabel(subject: UsageSubject['kind']): string {
  return subject === 'self' ? 'You' : subject === 'user' ? 'Own work' : 'People'
}

const kindName = (kind: 'user' | 'system', subject: UsageSubject['kind']): string => kind === 'system' ? 'System' : ownWorkLabel(subject)

const known = <T,>(value: T | null, format: (value: T) => string): string => value === null ? '—' : format(value)

function StatCells({ stat, format }: { stat: UsageStat | null; format: (value: number) => string }) {
  return <td className="usage-stat-cell">{stat ? <><span>{format(stat.min)}</span><span>{format(stat.mean)}</span><strong>{format(stat.max)}</strong></> : '—'}</td>
}

function Tile({ label, value, detail }: { label: string; value: string; detail?: ReactNode }) {
  return <div className="usage-tile"><dt>{label}</dt><dd><strong>{value}</strong>{detail && <small>{detail}</small>}</dd></div>
}

function Section({ id, title, description, children }: { id: string; title: string; description?: ReactNode; children: ReactNode }) {
  return <section aria-labelledby={`${id}-title`} className={workspaceClasses.surface} id={id}>
    <WorkspaceSurfaceHeader description={description} title={title} titleId={`${id}-title`} />
    {children}
  </section>
}

function PricingRow({ row, saved }: { row: ProviderPricingRow; saved: () => void }) {
  const [draft, setDraft] = useState<PricingDraft | null>(null)
  const [busy, setBusy] = useState(false)
  const [status, setStatus] = useState<FormStatusValue | null>(null)
  const ids = useId()
  const baseline = pricingDraft(row.pricing)
  useReportUnsavedChanges(row.providerId, draft !== null && pricingFields.some(({ key }) => draft[key] !== baseline[key]))
  async function put(pricing: ReturnType<typeof parsePricingDraft> | null, done: string) {
    if (pricing && 'error' in pricing) { setStatus({ failed: true, text: pricing.error }); return }
    setBusy(true)
    setStatus(null)
    try {
      await api<void>(providerPricingPath(row.providerId), jsonRequest({ pricing: pricing ? pricing.pricing : null }, 'PUT'))
      setDraft(null)
      setStatus({ failed: false, text: done })
      saved()
    } catch (failure) {
      setStatus({ failed: true, text: failureText(failure, 'The prices could not be saved.') })
    } finally {
      setBusy(false)
    }
  }
  return <li className="usage-pricing-row">
    <div className="usage-pricing-head">
      <span><strong>{row.providerName}</strong><small>{row.model || row.providerType} · {row.shared ? 'Shared' : 'Yours'}</small></span>
      {row.pricing
        ? <dl className="usage-prices">{pricingFields.map((field) => <div key={field.key}><dt>{field.label}</dt><dd>{formatPrice(row.pricing![field.key])}</dd></div>)}</dl>
        : <span className="muted">No prices</span>}
      {row.canEdit && !draft && <button onClick={() => { setDraft(baseline); setStatus(null) }} type="button">Edit prices</button>}
    </div>
    {!row.canEdit && <small className="muted">{row.shared ? 'An Administrator sets the prices of shared providers.' : 'You cannot change these prices.'}</small>}
    {draft && <form className="usage-pricing-form" onSubmit={(event) => { event.preventDefault(); void put(parsePricingDraft(draft), 'Prices saved. They apply to calls from now on.') }}>
      <fieldset disabled={busy}>
        <legend className="visually-hidden">Prices for {row.providerName}, USD per million tokens</legend>
        {pricingFields.map((field) => <label htmlFor={`${ids}-${field.key}`} key={field.key}>
          <span>{field.label}</span>
          <input id={`${ids}-${field.key}`} inputMode="decimal" max={1_000_000} min={0} onChange={(event) => setDraft({ ...draft, [field.key]: event.target.value })}
            required step="any" type="number" value={draft[field.key]} />
        </label>)}
      </fieldset>
      <div className="form-actions">
        <button disabled={busy} type="submit">Save prices</button>
        {row.pricing && <button disabled={busy} onClick={() => void put(null, 'Prices removed. Calls from now on are unpriced.')} type="button">Remove prices</button>}
        <button disabled={busy} onClick={() => { setDraft(null); setStatus(null) }} type="button">Cancel</button>
      </div>
    </form>}
    <FormStatus status={status} />
  </li>
}

function PricingPanel({ rows, saved }: { rows: readonly ProviderPricingRow[]; saved: () => void }) {
  return <Section description="Prices are in USD per million tokens. A call’s cost is fixed when it is recorded, so a change applies to calls from then on; earlier calls keep their cost, and calls without prices stay unpriced."
    id="usage-pricing" title="Pricing">
    {rows.length === 0 ? <p className="muted">No providers to price.</p> : <ul className="usage-pricing-list">
      {rows.map((row) => <PricingRow key={row.providerId} row={row} saved={saved} />)}
    </ul>}
  </Section>
}

function UsageReportBody({ report, totals, filter, now }: { report: UsageReport; totals: ReturnType<typeof filteredTotals>; filter: UsageFilter; now: Date }) {
  const subject = report.subject.kind
  const points = useMemo(() => foldSeries(report.series, filter), [report, filter])
  const providers = useMemo(() => providerSummaries(report, filter.kind), [report, filter.kind])
  const purposes = useMemo(() => purposeRows(report.byPurpose, filter.kind), [report, filter.kind])
  const calls = useMemo(() => filterCalls(report.recentCalls, filter), [report, filter])
  const domain = { from: Date.parse(report.from), to: Date.parse(report.to), bucket: report.bucket, timeZone: report.timeZone }
  const shownProviders = filter.providerId === null ? providers : providers.filter((row) => row.providerId === filter.providerId)
  const prefill = points.flatMap((point) => point.prefillTps ? [{ start: point.start, stat: point.prefillTps }] : [])
  const decode = points.flatMap((point) => point.decodeTps ? [{ start: point.start, stat: point.decodeTps }] : [])
  const share = cachedShare(totals)
  const outlives = rangeOutlivesRawRows(report, now)
  if (totals.calls === 0) return <WorkspaceEmptyState description={report.totals.calls === 0 ? 'No provider calls were recorded in this range.' : 'No calls match these filters in this range.'} title="No usage" />
  return <>
    <Section description={`${formatDateTime(report.from)} to ${formatDateTime(report.to)}${filter.kind === 'all' ? '' : ` · ${kindName(filter.kind, subject)} only`}`} id="usage-overview" title="Overview">
      <dl className="usage-tiles">
        <Tile label="Total tokens" value={formatTokens(totalTokens(totals))} detail={totals.uncountedCalls > 0 ? `${formatCount(totals.uncountedCalls)} calls with unknown counts not included` : undefined} />
        <Tile label="Input" value={formatTokens(totals.inputTokens)} detail={`${formatTokens(uncachedInputTokens(totals))} uncached · ${formatTokens(totals.cacheWriteInputTokens)} cache write`} />
        <Tile label="Cached share" value={formatShare(share)} detail={`${formatTokens(totals.cachedInputTokens)} cached input`} />
        <Tile label="Output" value={formatTokens(totals.outputTokens)} />
        <Tile label="Calls" value={formatCount(totals.calls)} detail={`${formatCount(totals.failedCalls)} failed · ${formatCount(totals.cancelledCalls)} cancelled`} />
        <Tile label="Estimated cost" value={formatUsd(totals.costUsd)} detail={totals.unpricedCalls > 0 ? `${formatCount(totals.unpricedCalls)} unpriced calls not included` : 'Every call priced'} />
      </dl>
    </Section>
    <Section description="Input is split into the part read from a prompt cache, the part written to one, and the rest." id="usage-tokens" title="Tokens over time">
      <StackedColumnChart domain={domain} format={formatTokens} label="Tokens per period by type"
        points={points.map((point) => ({ start: point.start, segments: tokenStack(point) }))} series={tokenSeries} />
    </Section>
    <Section description="Prefill reads the prompt; decode writes the reply. Each period shows its slowest and fastest call and the mean, from calls that reported timing." id="usage-speed" title="Speed">
      <h4 className="usage-chart-title">Prefill tokens per second</h4>
      {prefill.length > 0 ? <RangeBandChart color={series(1)} domain={domain} format={formatRate} label="Prefill tokens per second per period" points={prefill} unit="tok/s" />
        : <p className="muted">No call in this range reported prefill timing.</p>}
      <h4 className="usage-chart-title">Decode tokens per second</h4>
      {decode.length > 0 ? <RangeBandChart color={series(4)} domain={domain} format={formatRate} label="Decode tokens per second per period" points={decode} unit="tok/s" />
        : <p className="muted">No call in this range reported decode timing.</p>}
    </Section>
    <Section id="usage-calls" title="Calls and failures">
      <StackedColumnChart domain={domain} format={formatCount} label="Calls per period by outcome" totalLabel="Calls"
        points={points.map((point) => ({ start: point.start, segments: callStack(point) }))} series={callSeries} />
    </Section>
    <Section description={totals.unpricedCalls > 0 ? `${formatCount(totals.unpricedCalls)} calls had no price and are not included.` : 'From the prices in force when each call was recorded.'}
      id="usage-cost" title="Estimated cost">
      <StackedColumnChart domain={domain} format={formatUsd} label="Estimated cost per period"
        points={points.map((point) => ({ start: point.start, segments: [{ key: 'cost', value: point.costUsd }] }))} series={costSeries} />
    </Section>
    <Section description="Rates show lowest, mean and highest over the calls that reported them." id="usage-providers" title="By provider">
      <div className="usage-table-scroll"><table className="devices-table usage-table">
        <thead><tr>
          <th scope="col">Provider</th><th scope="col">Calls</th><th scope="col">Input</th><th scope="col">Cached</th><th scope="col">Cache write</th>
          <th scope="col">Output</th><th scope="col">Est. cost</th>
          <th scope="col">Prefill tok/s<small>low · mean · peak</small></th><th scope="col">Decode tok/s<small>low · mean · peak</small></th>
          <th scope="col">Time to first token<small>low · mean · high</small></th>
        </tr></thead>
        <tbody>{shownProviders.map((row) => <tr key={row.providerId}>
          <th scope="row">{row.providerName}{row.models.length > 0 && <small>{row.models.join(', ')}</small>}</th>
          <td>{formatCount(row.calls)}{row.failedCalls > 0 && <small>{formatCount(row.failedCalls)} failed</small>}</td>
          <td>{formatTokens(row.inputTokens)}</td>
          <td>{formatTokens(row.cachedInputTokens)}<small>{formatShare(cachedShare(row))}</small></td>
          <td>{formatTokens(row.cacheWriteInputTokens)}</td>
          <td>{formatTokens(row.outputTokens)}</td>
          <td>{formatUsd(row.costUsd)}{row.unpricedCalls > 0 && <small>{formatCount(row.unpricedCalls)} unpriced</small>}</td>
          <StatCells format={formatRate} stat={row.prefillTps} />
          <StatCells format={formatRate} stat={row.decodeTps} />
          <StatCells format={formatDuration} stat={row.ttftMs} />
        </tr>)}</tbody>
      </table></div>
    </Section>
    <Section description={`${ownWorkLabel(subject)}: chats, subagents, cron jobs and side questions. System: background work Harness does for ${subject === 'self' ? 'you' : 'the account'}, such as compaction, memory and Dreaming.${filter.providerId === null ? '' : ' This table covers every provider.'}`}
      id="usage-purposes" title="By purpose">
      <div className="usage-table-scroll"><table className="devices-table usage-table">
        <thead><tr><th scope="col">Purpose</th><th scope="col">Kind</th><th scope="col">Calls</th><th scope="col">Input</th><th scope="col">Cached</th><th scope="col">Output</th><th scope="col">Est. cost</th></tr></thead>
        <tbody>{purposes.map((row) => <tr key={row.purpose}>
          <th scope="row">{purposeLabel(row.purpose)}</th>
          <td><span className={`tone-badge usage-kind-${row.kind}`}>{kindName(row.kind, subject)}</span></td>
          <td>{formatCount(row.calls)}{row.failedCalls > 0 && <small>{formatCount(row.failedCalls)} failed</small>}</td>
          <td>{formatTokens(row.inputTokens)}</td>
          <td>{formatTokens(row.cachedInputTokens)}<small>{formatShare(cachedShare(row))}</small></td>
          <td>{formatTokens(row.outputTokens)}</td>
          <td>{formatUsd(row.costUsd)}</td>
        </tr>)}</tbody>
      </table></div>
    </Section>
    <Section description={`The newest ${report.recentCalls.length >= 100 ? '100 ' : ''}calls in this range. Harness keeps each call for ${report.rawRetentionDays} days and its totals for good, so ${outlives ? 'the older part of this range appears only in the totals and charts above' : 'older ranges appear only in the totals and charts'}.`}
      id="usage-recent" title="Recent calls">
      {calls.length === 0 ? <p className="muted">No recent calls match these filters.</p> : <div className="usage-table-scroll"><table className="devices-table usage-table">
        <thead><tr>
          <th scope="col">Completed</th><th scope="col">Purpose</th><th scope="col">Provider</th><th scope="col">Outcome</th><th scope="col">Input</th>
          <th scope="col">Cached</th><th scope="col">Output</th><th scope="col">First token</th><th scope="col">Prefill tok/s</th><th scope="col">Decode tok/s</th>
          <th scope="col">Duration</th><th scope="col">Est. cost</th>
        </tr></thead>
        <tbody>{calls.map((call, index) => <tr key={`${call.completedAt}:${index}`}>
          <th scope="row">{formatDateTime(call.completedAt)}</th>
          <td>{purposeLabel(call.purpose)}<small>{kindName(call.kind, subject)}</small></td>
          <td>{call.providerName}<small>{call.model}</small></td>
          <td><span className={`tone-badge usage-outcome-${call.outcome}`}>{call.outcome === 'succeeded' ? 'Succeeded' : call.outcome === 'failed' ? 'Failed' : 'Cancelled'}</span></td>
          <td>{known(call.inputTokens, formatTokens)}</td>
          <td>{known(call.cachedInputTokens, formatTokens)}{call.cacheWriteInputTokens ? <small>{formatTokens(call.cacheWriteInputTokens)} written</small> : null}</td>
          <td>{known(call.outputTokens, formatTokens)}</td>
          <td>{known(call.ttftMs, formatDuration)}</td>
          <td>{known(call.prefillTps, formatRate)}</td>
          <td>{known(call.decodeTps, formatRate)}</td>
          <td>{formatDuration(call.durationMs)}</td>
          <td>{known(call.costUsd, formatUsd)}</td>
        </tr>)}</tbody>
      </table></div>}
    </Section>
  </>
}

const userColumns: { key: UserSortKey; label: string }[] = [
  { key: 'name', label: 'Account' }, { key: 'tokens', label: 'Total tokens' }, { key: 'input', label: 'Input' }, { key: 'cached', label: 'Cached' },
  { key: 'output', label: 'Output' }, { key: 'calls', label: 'Calls' }, { key: 'failed', label: 'Failed' }, { key: 'system', label: 'System calls' },
  { key: 'cost', label: 'Est. cost' }, { key: 'last', label: 'Last call' },
]

function UsersTable({ users, open }: { users: readonly UsageUserRow[]; open: (userId: string) => void }) {
  const [sort, setSort] = useState<{ key: UserSortKey; descending: boolean }>({ key: 'tokens', descending: true })
  const rows = useMemo(() => sortUsers(users, sort.key, sort.descending), [users, sort])
  return <div className="usage-table-scroll"><table className="devices-table usage-table">
    <caption className="visually-hidden">Usage by account; choose a column to sort, an account to open its report.</caption>
    <thead><tr>{userColumns.map((column) => <th aria-sort={sort.key === column.key ? (sort.descending ? 'descending' : 'ascending') : undefined} key={column.key} scope="col">
      <button className="usage-sort" onClick={() => setSort((current) => ({ key: column.key, descending: current.key === column.key ? !current.descending : column.key !== 'name' }))} type="button">
        {column.label}<span aria-hidden="true">{sort.key === column.key ? (sort.descending ? ' ↓' : ' ↑') : ''}</span>
      </button>
    </th>)}</tr></thead>
    <tbody>{rows.map((row) => <tr key={row.userId}>
      <th scope="row"><button className="link-button" onClick={() => open(row.userId)} type="button">{row.displayName}</button></th>
      <td>{formatTokens(totalTokens(row))}</td><td>{formatTokens(row.inputTokens)}</td><td>{formatTokens(row.cachedInputTokens)}</td>
      <td>{formatTokens(row.outputTokens)}</td><td>{formatCount(row.calls)}</td><td>{formatCount(row.failedCalls)}</td><td>{formatCount(row.systemCalls)}</td>
      <td>{formatUsd(row.costUsd)}{row.unpricedCalls > 0 && <small>{formatCount(row.unpricedCalls)} unpriced</small>}</td>
      <td>{row.lastCallAt ? formatDateTime(row.lastCallAt) : 'Never'}</td>
    </tr>)}</tbody>
  </table></div>
}

type Loaded<T> = { value: T | null; error: string | null; loading: boolean }

const paneKey = (pane: Pane): string => pane.kind === 'user' ? `user:${pane.userId}` : pane.kind
const reportScope = (pane: Pane): UsageScope | null =>
  pane.kind === 'self' ? { kind: 'self' } : pane.kind === 'harness' ? { kind: 'harness' } : pane.kind === 'user' ? { kind: 'user', userId: pane.userId } : null

const sectionLinks = [
  { id: 'usage-overview', title: 'Overview', summary: 'Totals for the range' },
  { id: 'usage-tokens', title: 'Tokens', summary: 'Input, cache and output' },
  { id: 'usage-speed', title: 'Speed', summary: 'Prefill and decode tok/s' },
  { id: 'usage-calls', title: 'Calls', summary: 'Outcomes over time' },
  { id: 'usage-cost', title: 'Cost', summary: 'Estimated, in USD' },
  { id: 'usage-providers', title: 'By provider', summary: 'Tokens, cost and speed' },
  { id: 'usage-purposes', title: 'By purpose', summary: 'Your work and System' },
  { id: 'usage-recent', title: 'Recent calls', summary: 'Latest recorded activity' },
] as const

export function UsageView({ administrator }: { administrator: boolean }) {
  const dirtyPrices = useRef(new Set<string>())
  const trackPrices = useCallback((id: string, dirty: boolean) => {
    if (dirty) dirtyPrices.current.add(id)
    else dirtyPrices.current.delete(id)
  }, [])
  const { confirmDiscard, dialog, dismiss } = useDiscardConfirmation()
  useLeaveGuard(() => dirtyPrices.current.size > 0, dismiss)
  const [pane, setPane] = useState<Pane>({ kind: 'self' })
  const [choice, setChoice] = useState<UsageRangeChoice>({ kind: 'preset', preset: '30d' })
  const [custom, setCustom] = useState(() => ({ fromDate: localDate(29), toDate: localDate() }))
  const [filter, setFilter] = useState<UsageFilter>({ providerId: null, kind: 'all' })
  const [reload, setReload] = useState(0)
  const [report, setReport] = useState<Loaded<UsageReport> & { key: string }>({ key: '', value: null, error: null, loading: true })
  const [users, setUsers] = useState<Loaded<UsageUserRow[]>>({ value: null, error: null, loading: true })
  const [now, setNow] = useState(() => new Date())
  const ids = { provider: useId(), from: useId(), to: useId() }
  // The range is resolved again at each read, so a preset ("the last 7 days") ends at the time of the read or refresh.
  const rangeError = useMemo(() => { const range = resolveRange(choice, new Date()); return 'error' in range ? range.error : null }, [choice])
  const scope = reportScope(pane)
  const key = paneKey(pane)

  useEffect(() => {
    const at = new Date()
    const range = resolveRange(choice, at)
    if ('error' in range) return
    const controller = new AbortController()
    const readScope = reportScope(pane)
    const readKey = paneKey(pane)
    setNow(at)
    if (readScope) {
      const bucket = chooseBucket(range.to.getTime() - range.from.getTime())
      setReport((current) => ({ key: readKey, value: current.key === readKey ? current.value : null, error: null, loading: true }))
      api<UsageReport>(`${usageReportPath(readScope)}?${usageReportQuery(range, bucket, timeZone, readScope)}`, { signal: controller.signal })
        .then((value) => { if (!controller.signal.aborted) setReport({ key: readKey, value, error: null, loading: false }) })
        .catch((failure: unknown) => {
          if (!controller.signal.aborted) setReport((current) => ({ ...current, error: failureText(failure, 'Usage could not be read.'), loading: false }))
        })
    } else {
      setUsers((current) => ({ value: current.value, error: null, loading: true }))
      api<{ users: UsageUserRow[] }>(usageUsersPath(range), { signal: controller.signal })
        .then((value) => { if (!controller.signal.aborted) setUsers({ value: value.users, error: null, loading: false }) })
        .catch((failure: unknown) => {
          if (!controller.signal.aborted) setUsers((current) => ({ ...current, error: failureText(failure, 'Usage by account could not be read.'), loading: false }))
        })
    }
    return () => controller.abort()
  }, [pane, choice, reload])

  const choose = (next: Pane) => {
    if (paneKey(next) === key) return
    confirmDiscard(dirtyPrices.current.size > 0, () => {
      setPane(next)
      setFilter({ providerId: null, kind: 'all' })
    })
  }
  const refresh = useCallback(() => setReload((value) => value + 1), [])

  const shownReport = scope && report.key === key ? report.value : null
  const totals = useMemo(() => shownReport && filteredTotals(shownReport.series, filter), [shownReport, filter])
  const hasUsage = totals !== null && totals.calls > 0
  const pricing = shownReport?.subject.kind === 'self' ? shownReport.pricing : undefined
  const providerOptions = shownReport ? reportProviders(shownReport) : []
  const subjectKind = shownReport?.subject.kind ?? (pane.kind === 'harness' ? 'harness' : pane.kind === 'user' ? 'user' : 'self')
  const title = pane.kind === 'users' ? 'All accounts' : pane.kind === 'harness' ? 'Whole Harness'
    : pane.kind === 'user' ? shownReport?.subject.displayName ?? 'Account' : administrator ? 'My usage' : 'Usage'
  const loading = scope ? report.loading : users.loading
  const error = scope ? report.error : users.error

  const rail = <WorkspaceRail label="Usage">
    <WorkspaceHeader eyebrow="Statistics" title="Usage" titleId="usage-title" />
    <nav aria-label="Usage" className={workspaceClasses.list}>
      {administrator && <>
        <p className="eyebrow usage-rail-group">Whose usage</p>
        <button aria-current={pane.kind === 'self' ? 'true' : undefined} className={workspaceClasses.row} onClick={() => choose({ kind: 'self' })} type="button">
          <span><strong>My usage</strong><small>Your work and System</small></span></button>
        <button aria-current={pane.kind === 'users' || pane.kind === 'user' ? 'true' : undefined} className={workspaceClasses.row} onClick={() => choose({ kind: 'users' })} type="button">
          <span><strong>All accounts</strong><small>Every account’s totals</small></span></button>
        <button aria-current={pane.kind === 'harness' ? 'true' : undefined} className={workspaceClasses.row} onClick={() => choose({ kind: 'harness' })} type="button">
          <span><strong>Whole Harness</strong><small>Every call, everyone</small></span></button>
      </>}
      {(hasUsage || pricing) && <>
        <p className="eyebrow usage-rail-group">Sections</p>
        {hasUsage && sectionLinks.map((link) => <a className={workspaceClasses.row} href={`#${link.id}`} key={link.id}><span><strong>{link.title}</strong><small>{link.summary}</small></span></a>)}
        {pricing && <a className={workspaceClasses.row} href="#usage-pricing"><span><strong>Pricing</strong><small>USD per million tokens</small></span></a>}
      </>}
    </nav>
  </WorkspaceRail>

  return <>{dialog}<WorkspaceFrame labelledBy="usage-title" rail={rail} railLabel="Usage" view="usage">
    <WorkspaceContent labelledBy="usage-content-title">
      <WorkspaceHeader
        actions={pane.kind === 'user' ? <button onClick={() => choose({ kind: 'users' })} type="button">All accounts</button> : undefined}
        eyebrow={pane.kind === 'user' ? 'Account' : 'Usage'}
        meta={pane.kind === 'users' ? 'Every account’s calls in this range, including the System work done for it. Choose an account to open its report.'
          : pane.kind === 'harness' ? 'Every provider call Harness made, for every account.'
            : pane.kind === 'user' ? 'This account’s calls, its own work and the System work Harness did for it.'
              : 'Provider calls made for you: your own work and the System work Harness does for you in the background.'}
        title={title}
        titleId="usage-content-title"
      />
      <WorkspaceBody className="usage-body">
        <div aria-label="Usage filters" className="usage-filters" role="group">
          <SegmentedControl label="Range" onChange={(value) => setChoice(value === 'custom'
            ? { kind: 'custom', ...custom }
            : { kind: 'preset', preset: value as RangePresetId })}
          options={[...rangePresets.map((preset) => ({ value: preset.id as string, label: preset.id, title: `Last ${preset.label}` })), { value: 'custom', label: 'Custom' }]}
          value={choice.kind === 'custom' ? 'custom' : choice.preset} />
          {choice.kind === 'custom' && <form className="usage-custom-range" onSubmit={(event) => { event.preventDefault(); setChoice({ kind: 'custom', ...custom }) }}>
            <label htmlFor={ids.from}>From</label>
            <input id={ids.from} max={custom.toDate || undefined} onChange={(event) => setCustom({ ...custom, fromDate: event.target.value })} type="date" value={custom.fromDate} />
            <label htmlFor={ids.to}>To</label>
            <input id={ids.to} min={custom.fromDate || undefined} onChange={(event) => setCustom({ ...custom, toDate: event.target.value })} type="date" value={custom.toDate} />
            <button type="submit">Apply</button>
          </form>}
          {scope && <>
            <label className="usage-filter-select" htmlFor={ids.provider}><span>Provider</span>
              <select id={ids.provider} onChange={(event) => setFilter({ ...filter, providerId: event.target.value || null })} value={filter.providerId ?? ''}>
                <option value="">All providers</option>
                {filter.providerId && !providerOptions.some(provider => provider.id === filter.providerId) &&
                  <option value={filter.providerId}>Selected provider (no calls in range)</option>}
                {providerOptions.map((provider) => <option key={provider.id} value={provider.id}>{provider.name}</option>)}
              </select>
            </label>
            <SegmentedControl label="Kind of work" onChange={(kind: KindFilter) => setFilter({ ...filter, kind })}
              options={[{ value: 'all', label: 'All' }, { value: 'user', label: ownWorkLabel(subjectKind) }, { value: 'system', label: 'System', title: 'Background work Harness does for the account' }]}
              value={filter.kind} />
            {(filter.providerId !== null || filter.kind !== 'all') && <button type="button" onClick={() => {
              setFilter({ providerId: null, kind: 'all' })
              document.getElementById(ids.provider)?.focus()
            }}>Clear filters</button>}
          </>}
          <button disabled={loading} onClick={refresh} type="button">{loading ? 'Refreshing…' : 'Refresh'}</button>
        </div>
        {rangeError && <p className="error" role="alert">{rangeError}</p>}
        {error && <div className="error" role="alert"><span>{error}</span><button onClick={refresh} type="button">Retry</button></div>}
        <div aria-busy={loading} className={`usage-content${loading ? ' usage-refreshing' : ''}`}>
          {scope
            ? shownReport && totals
              ? <UsageReportBody totals={totals} filter={filter} now={now} report={shownReport} />
              : !error && !rangeError && <p className="muted" role="status">Loading usage…</p>
            : users.value
              ? users.value.length === 0 ? <WorkspaceEmptyState title="No accounts" /> : <section aria-labelledby="usage-users-title" className={workspaceClasses.surface}>
                <WorkspaceSurfaceHeader description="Totals include each account’s System work. Estimated cost covers priced calls only." title="Accounts" titleId="usage-users-title" />
                <UsersTable open={(userId) => choose({ kind: 'user', userId })} users={users.value} />
              </section>
              : !error && !rangeError && <p className="muted" role="status">Loading accounts…</p>}
          {pricing && <SettingsDirtyContext value={trackPrices}><PricingPanel rows={pricing} saved={refresh} /></SettingsDirtyContext>}
        </div>
      </WorkspaceBody>
    </WorkspaceContent>
  </WorkspaceFrame></>
}
