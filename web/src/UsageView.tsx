// The Usage view: provider calls made for an account, their tokens, speed, failures and estimated cost over time, split
// into the account's own work and the background work Harness does for it (System). Administrators also see every
// account's totals and the whole Harness.
import { useCallback, useEffect, useId, useMemo, useRef, useState, type ReactNode } from 'react'
import { SettingsDirtyContext, useReportUnsavedChanges } from './settingsDirty.ts'
import { useDiscardConfirmation, useLeaveGuard } from './DiscardChangesDialog.tsx'
import { api, failureText, jsonRequest } from './appApi.ts'
import {
  ConfirmButton, FormStatus, SegmentedControl, WorkspaceBody, WorkspaceContent, WorkspaceEmptyState, WorkspaceFrame, WorkspaceHeader, WorkspaceRail,
  WorkspaceSurfaceHeader, type FormStatusValue,
} from './AppPrimitives.tsx'
import { workspaceClasses } from './viewArchitecture.ts'
import { KeyboardScrollable } from './messageBody.ts'
import { formatDateTime } from './dateTime.ts'
import { RangeBandChart, StackedColumnChart, type ChartSeries } from './UsageCharts.tsx'
import {
  cachedShare, callStack, chooseBucket, filterCalls, filteredTotals, foldSeries, formatCount, formatDuration, formatPrice, formatRate,
  formatShare, formatTokens, formatUsd, parsePricingDraft, pricingDraft, pricingFields, providerPricingPath, providerSummaries,
  purposeLabel, purposeRows, rangeOutlivesRawRows, rangePresets, reportProviders, resolveRange, sortUsers, tokenStack, totalTokens,
  hasPricedCalls, hasTokenCounts, uncachedInputTokens, usageReportPath, usageReportQuery, usageUsersPath,
  type KindFilter, type PricingDraft, type ProviderPricingRow, type RangePresetId, type UsageFilter, type UsageRangeChoice, type UsageReport,
  type UsageScope, type UsageStat, type UsageTotals, type UsageSubject, type UsageUserRow, type UserSortKey,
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

const tokenAmount = (totals: UsageTotals, count: number) => totals.calls === 0 || hasTokenCounts(totals) ? formatTokens(count) : '—'
const costAmount = (totals: UsageTotals) => totals.calls === 0 || hasPricedCalls(totals) ? formatUsd(totals.costUsd) : 'Unpriced'
const unpricedNote = (totals: UsageTotals) => totals.unpricedCalls > 0 && hasPricedCalls(totals)
  ? <small>{formatCount(totals.unpricedCalls)} unpriced</small> : null

function StatCells({ label, stat, format }: { label: string; stat: UsageStat | null; format: (value: number) => string }) {
  return <td data-label={label}>{stat
    ? <span>{format(stat.min)} · {format(stat.mean)} · <strong>{format(stat.max)}</strong></span>
    : '—'}</td>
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
  const edit = useRef<HTMLButtonElement>(null)
  const baseline = pricingDraft(row.pricing)
  const dirty = draft !== null && pricingFields.some(({ key }) => draft[key] !== baseline[key])
  const { confirmDiscard, dialog } = useDiscardConfirmation()
  function closeEditor() {
    setDraft(null)
    requestAnimationFrame(() => {
      if (document.activeElement === document.body) edit.current?.focus()
    })
  }
  useReportUnsavedChanges(row.providerId, dirty)
  async function put(pricing: ReturnType<typeof parsePricingDraft> | null, done: string) {
    if (busy || !row.canEdit) return
    if (pricing && 'error' in pricing) { setStatus({ failed: true, text: pricing.error }); return }
    setBusy(true)
    setStatus(null)
    try {
      await api<void>(providerPricingPath(row.providerId), jsonRequest({ pricing: pricing ? pricing.pricing : null }, 'PUT'))
      closeEditor()
      setStatus({ failed: false, text: done })
      saved()
    } catch (failure) {
      setStatus({ failed: true, text: failureText(failure, 'The prices could not be saved.') })
    } finally {
      setBusy(false)
    }
  }
  return <li className="usage-pricing-row">
    {dialog}
    <div className="usage-pricing-head">
      <span><strong>{row.providerName}</strong><small>{row.model || row.providerType} · {row.shared ? 'Shared' : 'Yours'}</small></span>
      {row.pricing
        ? <dl className="usage-prices">{pricingFields.map((field) => <div key={field.key}><dt>{field.label}</dt><dd>{formatPrice(row.pricing![field.key])}</dd></div>)}</dl>
        : <span className="muted">No prices</span>}
      {row.canEdit && !draft && <button ref={edit} onClick={() => { setDraft(baseline); setStatus(null) }} type="button">Edit prices</button>}
    </div>
    {!row.canEdit && <small className="muted">{row.shared ? 'An Administrator sets the prices of shared providers.' : 'You cannot change these prices.'}</small>}
    {draft && <form className="usage-pricing-form" onSubmit={(event) => { event.preventDefault(); void put(parsePricingDraft(draft), 'Prices saved. They apply to calls from now on.') }}>
      <fieldset disabled={busy || !row.canEdit}>
        <legend className="visually-hidden">Prices for {row.providerName}, USD per million tokens</legend>
        {pricingFields.map((field) => <label htmlFor={`${ids}-${field.key}`} key={field.key}>
          <span>{field.label}</span>
          <input autoFocus={field.key === pricingFields[0].key} id={`${ids}-${field.key}`} inputMode="decimal" max={1_000_000} min={0} onChange={(event) => setDraft({ ...draft, [field.key]: event.target.value })}
            required step="any" type="number" value={draft[field.key]} />
        </label>)}
      </fieldset>
      <div className="form-actions">
        {row.canEdit && <button disabled={busy} type="submit">{busy ? 'Saving…' : 'Save prices'}</button>}
        {row.canEdit && row.pricing && <ConfirmButton disabled={busy} confirmLabel="Confirm removal"
          message={`Remove prices for ${row.providerName}? Future calls will be unpriced.${dirty ? ' Your unsaved price changes will be discarded.' : ''}`}
          onConfirm={() => void put(null, 'Prices removed. Calls from now on are unpriced.')}>Remove prices</ConfirmButton>}
        <button disabled={busy} onClick={() => confirmDiscard(dirty, () => { closeEditor(); setStatus(null) })} type="button">Cancel</button>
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
        <Tile label="Total tokens" value={tokenAmount(totals, totalTokens(totals))} detail={totals.uncountedCalls > 0 ? `${formatCount(totals.uncountedCalls)} ${totals.uncountedCalls === 1 ? 'call' : 'calls'} without counts` : undefined} />
        <Tile label="Input" value={tokenAmount(totals, totals.inputTokens)} detail={hasTokenCounts(totals) ? `${formatTokens(uncachedInputTokens(totals))} uncached · ${formatTokens(totals.cacheWriteInputTokens)} cache write` : undefined} />
        <Tile label="Cached share" value={formatShare(share)} detail={hasTokenCounts(totals) ? `${formatTokens(totals.cachedInputTokens)} cached input` : undefined} />
        <Tile label="Output" value={tokenAmount(totals, totals.outputTokens)} />
        <Tile label="Calls" value={formatCount(totals.calls)} detail={`${formatCount(totals.failedCalls)} failed · ${formatCount(totals.cancelledCalls)} cancelled`} />
        <Tile label="Estimated cost" value={costAmount(totals)} detail={totals.unpricedCalls > 0
          ? `${formatCount(totals.unpricedCalls)} ${totals.unpricedCalls === 1 ? 'call' : 'calls'} without a price` : 'Every call priced'} />
      </dl>
    </Section>
    <Section description="Input is split into the part read from a prompt cache, the part written to one, and the rest." id="usage-tokens" title="Tokens over time">
      {hasTokenCounts(totals) ? <StackedColumnChart domain={domain} format={formatTokens} label="Tokens per period by type"
        points={points.filter(hasTokenCounts).map(point => ({ start: point.start, segments: tokenStack(point) }))} series={tokenSeries} />
        : <p className="muted">No call in this range reported token counts.</p>}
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
    <Section description="Estimates include only priced calls, using the prices in effect when each call was recorded."
      id="usage-cost" title="Estimated cost">
      {hasPricedCalls(totals) ? <StackedColumnChart domain={domain} format={formatUsd} label="Estimated cost per period"
        points={points.filter(hasPricedCalls).map(point => ({ start: point.start, segments: [{ key: 'cost', value: point.costUsd }] }))} series={costSeries} />
        : <p className="muted">No calls in this range have a price. Changes to pricing apply to future calls.</p>}
    </Section>
    <Section description="Rates and times show the lowest, mean and highest values reported. A dash means no measurement was available." id="usage-providers" title="By provider">
      <KeyboardScrollable as="div" className="usage-table-scroll" contentKey={shownProviders} label="Usage by provider"><table className="devices-table usage-table">
        <thead><tr>
          <th scope="col">Provider</th><th scope="col">Calls</th><th scope="col">Input</th><th scope="col">Cached</th><th scope="col">Cache write</th>
          <th scope="col">Output</th><th scope="col">Est. cost</th>
          <th scope="col">Prefill tok/s<small>low · mean · peak</small></th><th scope="col">Decode tok/s<small>low · mean · peak</small></th>
          <th scope="col">Time to first token<small>low · mean · high</small></th>
        </tr></thead>
        <tbody>{shownProviders.map((row) => <tr key={row.providerId}>
          <th scope="row">{row.providerName}{row.models.length > 0 && <small>{row.models.join(', ')}</small>}</th>
          <td data-label="Calls">{formatCount(row.calls)}{row.failedCalls > 0 && <small>{formatCount(row.failedCalls)} failed</small>}</td>
          <td data-label="Input">{tokenAmount(row, row.inputTokens)}</td>
          <td data-label="Cached">{tokenAmount(row, row.cachedInputTokens)}<small>{formatShare(cachedShare(row))}</small></td>
          <td data-label="Cache write">{tokenAmount(row, row.cacheWriteInputTokens)}</td>
          <td data-label="Output">{tokenAmount(row, row.outputTokens)}</td>
          <td data-label="Est. cost">{costAmount(row)}{unpricedNote(row)}</td>
          <StatCells label="Prefill tok/s" format={formatRate} stat={row.prefillTps} />
          <StatCells label="Decode tok/s" format={formatRate} stat={row.decodeTps} />
          <StatCells label="Time to first token" format={formatDuration} stat={row.ttftMs} />
        </tr>)}</tbody>
      </table></KeyboardScrollable>
    </Section>
    <Section description={`${ownWorkLabel(subject)}: chats, subagents, cron jobs and side questions. System: background work Harness does for ${subject === 'self' ? 'you' : 'the account'}, such as compaction, memory and Dreaming.${filter.providerId === null ? '' : ' This table covers every provider.'}`}
      id="usage-purposes" title="By purpose">
      <KeyboardScrollable as="div" className="usage-table-scroll" contentKey={purposes} label="Usage by purpose"><table className="devices-table usage-table">
        <thead><tr><th scope="col">Purpose</th><th scope="col">Kind</th><th scope="col">Calls</th><th scope="col">Input</th><th scope="col">Cached</th><th scope="col">Output</th><th scope="col">Est. cost</th></tr></thead>
        <tbody>{purposes.map((row) => <tr key={row.purpose}>
          <th scope="row">{purposeLabel(row.purpose)}</th>
          <td data-label="Kind"><span className={`tone-badge usage-kind-${row.kind}`}>{kindName(row.kind, subject)}</span></td>
          <td data-label="Calls">{formatCount(row.calls)}{row.failedCalls > 0 && <small>{formatCount(row.failedCalls)} failed</small>}</td>
          <td data-label="Input">{tokenAmount(row, row.inputTokens)}</td>
          <td data-label="Cached">{tokenAmount(row, row.cachedInputTokens)}<small>{formatShare(cachedShare(row))}</small></td>
          <td data-label="Output">{tokenAmount(row, row.outputTokens)}</td>
          <td data-label="Est. cost">{costAmount(row)}{unpricedNote(row)}</td>
        </tr>)}</tbody>
      </table></KeyboardScrollable>
    </Section>
    <Section description={`The newest ${report.recentCalls.length >= 100 ? '100 ' : ''}calls in this range. Harness keeps each call for ${report.rawRetentionDays} days and totals for the lifetime of the account, so ${outlives ? 'the older part of this range appears only in the totals and charts above' : 'older ranges appear only in the totals and charts'}.`}
      id="usage-recent" title="Recent calls">
      {calls.length === 0 ? <p className="muted">No recent calls match these filters.</p> : <KeyboardScrollable as="div" className="usage-table-scroll" contentKey={calls} label="Recent calls"><table className="devices-table usage-table">
        <thead><tr>
          <th scope="col">Completed</th><th scope="col">Purpose</th><th scope="col">Provider</th><th scope="col">Outcome</th><th scope="col">Input</th>
          <th scope="col">Cached</th><th scope="col">Output</th><th scope="col">First token</th><th scope="col">Prefill tok/s</th><th scope="col">Decode tok/s</th>
          <th scope="col">Duration</th><th scope="col">Est. cost</th>
        </tr></thead>
        <tbody>{calls.map((call, index) => <tr key={`${call.completedAt}:${index}`}>
          <th scope="row">{formatDateTime(call.completedAt)}</th>
          <td data-label="Purpose">{purposeLabel(call.purpose)}<small>{kindName(call.kind, subject)}</small></td>
          <td data-label="Provider">{call.providerName}<small>{call.model}</small></td>
          <td data-label="Outcome"><span className={`tone-badge usage-outcome-${call.outcome}`}>{call.outcome === 'succeeded' ? 'Succeeded' : call.outcome === 'failed' ? 'Failed' : 'Cancelled'}</span></td>
          <td data-label="Input">{known(call.inputTokens, formatTokens)}</td>
          <td data-label="Cached">{known(call.cachedInputTokens, formatTokens)}{call.cacheWriteInputTokens ? <small>{formatTokens(call.cacheWriteInputTokens)} written</small> : null}</td>
          <td data-label="Output">{known(call.outputTokens, formatTokens)}</td>
          <td data-label="First token">{known(call.ttftMs, formatDuration)}</td>
          <td data-label="Prefill tok/s">{known(call.prefillTps, formatRate)}</td>
          <td data-label="Decode tok/s">{known(call.decodeTps, formatRate)}</td>
          <td data-label="Duration">{formatDuration(call.durationMs)}</td>
          <td data-label="Est. cost">{call.costUsd === null ? 'Unpriced' : formatUsd(call.costUsd)}</td>
        </tr>)}</tbody>
      </table></KeyboardScrollable>}
    </Section>
  </>
}

const userLabels: Record<UserSortKey, string> = {
  name: 'Account', tokens: 'Total tokens', input: 'Input', cached: 'Cached', output: 'Output',
  calls: 'Calls', failed: 'Failed', system: 'System calls', cost: 'Est. cost', last: 'Last call',
}
const userColumns = Object.keys(userLabels) as UserSortKey[]

function UsersTable({ users, open }: { users: readonly UsageUserRow[]; open: (userId: string) => void }) {
  const [sort, setSort] = useState<{ key: UserSortKey; descending: boolean }>({ key: 'tokens', descending: true })
  const rows = useMemo(() => sortUsers(users, sort.key, sort.descending), [users, sort])
  const sortBy = (key: UserSortKey) => setSort(current => ({
    key, descending: current.key === key ? !current.descending : key !== 'name',
  }))
  return <>
    {/* Stacked rows hide the column headings. Both sets of controls use the same order. */}
    <div className="usage-mobile-sort">
      <label>Sort by<select value={sort.key} onChange={event => {
        const key = userColumns.find(key => key === event.target.value)
        if (key) sortBy(key)
      }}>
        {userColumns.map(key => <option key={key} value={key}>{userLabels[key]}</option>)}
      </select></label>
      <label>Order<select value={sort.descending ? 'desc' : 'asc'} onChange={event => setSort({ key: sort.key, descending: event.target.value === 'desc' })}>
        <option value="desc">{sort.key === 'name' ? 'Z to A' : sort.key === 'last' ? 'Newest first' : 'Highest first'}</option>
        <option value="asc">{sort.key === 'name' ? 'A to Z' : sort.key === 'last' ? 'Oldest first' : 'Lowest first'}</option>
      </select></label>
    </div>
    <KeyboardScrollable as="div" className="usage-table-scroll" contentKey={users} label="Usage by account">
      <table className="devices-table usage-table">
        <caption className="visually-hidden">Usage by account. Choose a metric to sort or an account to open its report.</caption>
        <thead><tr>{userColumns.map(key => <th aria-label={userLabels[key]}
          aria-sort={sort.key === key ? (sort.descending ? 'descending' : 'ascending') : undefined} key={key} scope="col">
          <button className="usage-sort" onClick={() => sortBy(key)} type="button">
            {userLabels[key]}<span aria-hidden="true">{sort.key === key ? (sort.descending ? ' ↓' : ' ↑') : ''}</span>
          </button>
        </th>)}</tr></thead>
        <tbody>{rows.map(row => <tr key={row.userId}>
          <th scope="row"><button className="link-button" onClick={() => open(row.userId)} type="button">{row.displayName}</button></th>
          <td data-label={userLabels.tokens}>{tokenAmount(row, totalTokens(row))}</td>
          <td data-label={userLabels.input}>{tokenAmount(row, row.inputTokens)}</td>
          <td data-label={userLabels.cached}>{tokenAmount(row, row.cachedInputTokens)}</td>
          <td data-label={userLabels.output}>{tokenAmount(row, row.outputTokens)}</td>
          <td data-label={userLabels.calls}>{formatCount(row.calls)}</td>
          <td data-label={userLabels.failed}>{formatCount(row.failedCalls)}</td>
          <td data-label={userLabels.system}>{formatCount(row.systemCalls)}</td>
          <td data-label={userLabels.cost}>{costAmount(row)}{unpricedNote(row)}</td>
          <td data-label={userLabels.last}>{row.lastCallAt ? formatDateTime(row.lastCallAt) : 'Never'}</td>
        </tr>)}</tbody>
      </table>
    </KeyboardScrollable>
  </>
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
  const [users, setUsers] = useState<Loaded<{ rows: UsageUserRow[]; range: string }>>({ value: null, error: null, loading: true })
  const [now, setNow] = useState(() => new Date())
  const ids = { provider: useId(), from: useId(), to: useId() }
  // The range is resolved again at each read, so a preset ("the last 7 days") ends at the time of the read or refresh.
  const rangeError = useMemo(() => { const range = resolveRange(choice, new Date()); return 'error' in range ? range.error : null }, [choice])
  const scope = reportScope(pane)
  const key = paneKey(pane)

  useEffect(() => {
    const at = new Date()
    const range = resolveRange(choice, at)
    if ('error' in range) {
      // The previous read was aborted. Keep any displayed data and pricing drafts, but retire its busy/error state.
      setReport(current => ({ ...current, error: null, loading: false }))
      setUsers(current => ({ ...current, error: null, loading: false }))
      return
    }
    const controller = new AbortController()
    const readScope = reportScope(pane)
    const readKey = paneKey(pane)
    if (readScope) {
      const bucket = chooseBucket(range.to.getTime() - range.from.getTime())
      setReport((current) => ({ key: readKey, value: current.key === readKey ? current.value : null, error: null, loading: true }))
      api<UsageReport>(`${usageReportPath(readScope)}?${usageReportQuery(range, bucket, timeZone, readScope)}`, { signal: controller.signal })
        .then((value) => {
          if (controller.signal.aborted) return
          setNow(at)
          setReport({ key: readKey, value, error: null, loading: false })
        })
        .catch((failure: unknown) => {
          if (!controller.signal.aborted) setReport((current) => ({ ...current, error: failureText(failure, 'Usage could not be read.'), loading: false }))
        })
    } else {
      setUsers((current) => ({ value: current.value, error: null, loading: true }))
      api<{ users: UsageUserRow[] }>(usageUsersPath(range), { signal: controller.signal })
        .then((value) => {
          if (controller.signal.aborted) return
          const period = `${formatDateTime(range.from.toISOString())} to ${formatDateTime(range.to.toISOString())}`
          setUsers({ value: { rows: value.users, range: period }, error: null, loading: false })
        })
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
  const loading = !rangeError && (scope ? report.loading : users.loading)
  const error = rangeError ? null : scope ? report.key === key ? report.error : null : users.error
  const previousRange = shownReport ? `${formatDateTime(shownReport.from)} to ${formatDateTime(shownReport.to)}`
    : !scope ? users.value?.range : null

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
              : 'Your provider calls, including background work by Harness (System).'}
        title={title}
        titleId="usage-content-title"
      />
      <WorkspaceBody className="usage-body">
        <div aria-label="Usage filters" className="usage-filters" role="group">
          <SegmentedControl className="usage-range-options" label="Range" onChange={(value) => setChoice(value === 'custom'
            ? { kind: 'custom', ...custom }
            : { kind: 'preset', preset: value as RangePresetId })}
          options={[...rangePresets.map((preset) => ({ value: preset.id as string, label: preset.id, title: `Last ${preset.label}` })), { value: 'custom', label: 'Custom' }]}
          value={choice.kind === 'custom' ? 'custom' : choice.preset} />
          {choice.kind === 'custom' && <form className="usage-custom-range" onSubmit={(event) => { event.preventDefault(); setChoice({ kind: 'custom', ...custom }) }}>
            <label htmlFor={ids.from}>From
              <input id={ids.from} max={custom.toDate || undefined} onChange={(event) => setCustom({ ...custom, fromDate: event.target.value })} type="date" value={custom.fromDate} />
            </label>
            <label htmlFor={ids.to}>To
              <input id={ids.to} min={custom.fromDate || undefined} onChange={(event) => setCustom({ ...custom, toDate: event.target.value })} type="date" value={custom.toDate} />
            </label>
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
          <button disabled={loading || !!rangeError} onClick={refresh} type="button">{loading ? 'Refreshing…' : 'Refresh'}</button>
        </div>
        {rangeError && <p className="error" role="alert">{rangeError}</p>}
        {error && <div className="error" role="alert"><span>{error}</span><button onClick={refresh} type="button">Retry</button></div>}
        {previousRange && (error || rangeError || loading) && <p className="muted" role="status">
          Showing the last loaded range, {previousRange}.
        </p>}
        <div aria-busy={loading} className={`usage-content${loading ? ' usage-refreshing' : ''}`}>
          {scope
            ? shownReport && totals
              ? <UsageReportBody totals={totals} filter={filter} now={now} report={shownReport} />
              : !error && !rangeError && <p className="muted" role="status">Loading usage…</p>
            : users.value
              ? users.value.rows.length === 0 ? <WorkspaceEmptyState title="No accounts" description={users.value.range} /> : <section aria-labelledby="usage-users-title" className={workspaceClasses.surface}>
                <WorkspaceSurfaceHeader description={`${users.value.range} · Totals include each account’s System work. Estimated cost covers priced calls only.`} title="Accounts" titleId="usage-users-title" />
                <UsersTable open={(userId) => choose({ kind: 'user', userId })} users={users.value.rows} />
              </section>
              : !error && !rangeError && <p className="muted" role="status">Loading accounts…</p>}
          {pricing && <SettingsDirtyContext value={trackPrices}><PricingPanel rows={pricing} saved={refresh} /></SettingsDirtyContext>}
        </div>
      </WorkspaceBody>
    </WorkspaceContent>
  </WorkspaceFrame></>
}
