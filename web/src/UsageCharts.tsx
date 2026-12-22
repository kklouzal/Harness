// Inline-SVG charts for the Usage view: stacked columns over time and a min–max band with a mean line. One y-axis each;
// hover or arrow keys show every series of a bucket; a table view carries every value without hovering. Colours are the
// --usage-series-* tokens (styles.css), validated for both themes' card surfaces.
import { useEffect, useId, useRef, useState, type KeyboardEvent, type PointerEvent, type ReactNode, type RefObject } from 'react'
import { KeyboardScrollable } from './messageBody.ts'
import {
  axisDateFormat, bucketLabel, bucketMs, contiguousRuns, niceTicks, stackExtents, timeTicks,
  type StackSegment, type UsageBucket, type UsageStat,
} from './usage.ts'

export type ChartSeries = { key: string; label: string; color: string }
type Domain = { from: number; to: number; bucket: UsageBucket; timeZone: string }

const PLOT_HEIGHT = 180
const TOP = 10
const AXIS_BAND = 26
const LEFT = 52
const RIGHT = 12
const HEIGHT = TOP + PLOT_HEIGHT + AXIS_BAND

/** The chart's drawn width, following its container. */
function useWidth(): [RefObject<HTMLDivElement | null>, number] {
  const ref = useRef<HTMLDivElement>(null)
  const [width, setWidth] = useState(640)
  useEffect(() => {
    const element = ref.current
    if (!element || typeof ResizeObserver === 'undefined') return
    const observer = new ResizeObserver(([entry]) => {
      if (entry) setWidth(Math.max(240, Math.floor(entry.contentRect.width)))
    })
    observer.observe(element)
    return () => observer.disconnect()
  }, [])
  return [ref, width]
}

/** The x scale of a range: bucket starts and ends in pixels. The domain widens to whole buckets at either end. */
function timeScale(domain: Domain, starts: readonly number[], width: number) {
  const size = bucketMs[domain.bucket]
  const from = Math.min(domain.from, starts[0] ?? domain.from)
  const to = Math.max(domain.to, (starts.at(-1) ?? domain.to - size) + size)
  const plotWidth = width - LEFT - RIGHT
  const x = (time: number) => LEFT + ((time - from) / (to - from)) * plotWidth
  return { x, from, to, slot: (size / (to - from)) * plotWidth, size }
}

/** A column whose data end has 4px rounded corners and whose base is square. */
function columnPath(x: number, y: number, width: number, height: number, radius: number): string {
  const r = Math.max(0, Math.min(radius, width / 2, height))
  return `M${x},${y + height}V${y + r}Q${x},${y} ${x + r},${y}H${x + width - r}Q${x + width},${y} ${x + width},${y + r}V${y + height}Z`
}

function Axes({ width, ticks, y, format, timeAxis }: {
  width: number
  ticks: readonly number[]
  y: (value: number) => number
  format: (value: number) => string
  timeAxis: { x: (time: number) => number; ticks: readonly number[]; label: (time: number) => string }
}) {
  return <g className="usage-chart-axes">
    {ticks.map((tick) => <g key={tick}>
      <line className={tick === 0 ? 'usage-chart-baseline' : 'usage-chart-grid'} x1={LEFT} x2={width - RIGHT} y1={y(tick)} y2={y(tick)} />
      <text className="usage-chart-tick" dominantBaseline="middle" textAnchor="end" x={LEFT - 8} y={y(tick)}>{format(tick)}</text>
    </g>)}
    {timeAxis.ticks.map((time) => {
      // A label near either end of the plot is anchored inward, so it is never cut off by the chart's edge.
      const x = timeAxis.x(time)
      const anchor = x < LEFT + 28 ? 'start' : x > width - RIGHT - 28 ? 'end' : 'middle'
      return <text className="usage-chart-tick" key={time} textAnchor={anchor} x={anchor === 'end' ? width - RIGHT : x} y={TOP + PLOT_HEIGHT + 18}>{timeAxis.label(time)}</text>
    })}
  </g>
}

/** The readout for one bucket: values lead, names follow, each keyed by a short stroke of its colour. */
function Tooltip({ left, width, title, rows }: { left: number; width: number; title: string; rows: { key: string; color?: string; label: string; value: string }[] }) {
  // Keep the readout inside the chart on narrow screens, even near the middle bucket.
  const inset = `clamp(0px, ${Math.min(left, width - left) + 10}px, 100% - 12rem)`
  return <div role="status" aria-atomic="true" className="usage-chart-tooltip"
    style={{ maxWidth: 'min(100%, 12rem)', ...(left > width / 2 ? { right: inset } : { left: inset }) }}>
    <p>{title}</p>
    {rows.map((row) => <div key={row.key}>
      {row.color ? <span className="usage-line-key" style={{ background: row.color }} /> : <span className="usage-line-key empty" />}
      <strong>{row.value}</strong><span>{row.label}</span>
    </div>)}
  </div>
}

/** Arrow keys, Home and End move the readout between buckets of a focused chart. */
function useActivePoint(count: number) {
  const [active, setActive] = useState<number | null>(null)
  const shown = active !== null && active < count ? active : null
  const onKeyDown = (event: KeyboardEvent<SVGSVGElement>) => {
    if (count === 0) return
    if (event.key === 'Escape' && shown !== null) {
      event.preventDefault()
      event.stopPropagation()
      setActive(null)
      return
    }
    const current = shown ?? count - 1
    const next = event.key === 'ArrowLeft' ? Math.max(0, current - 1) : event.key === 'ArrowRight' ? Math.min(count - 1, current + 1)
      : event.key === 'Home' ? 0 : event.key === 'End' ? count - 1 : null
    if (next === null) return
    event.preventDefault()
    setActive(next)
  }
  return { active: shown, setActive, onKeyDown, onFocus: () => setActive((value) => value ?? (count > 0 ? count - 1 : null)), onBlur: () => setActive(null) }
}

/** The bucket nearest the pointer. */
function nearest(points: readonly { start: number }[], center: (start: number) => number, pointerX: number): number | null {
  let best: number | null = null
  let distance = Infinity
  points.forEach((point, index) => {
    const gap = Math.abs(center(point.start) - pointerX)
    if (gap < distance) { distance = gap; best = index }
  })
  return best
}

function pointerX(event: PointerEvent<SVGSVGElement>): number {
  const box = event.currentTarget.getBoundingClientRect()
  return event.clientX - box.left
}

function Legend({ series, mark = 'rect' }: { series: readonly ChartSeries[]; mark?: 'rect' | 'line' }) {
  return <ul className="usage-legend">
    {series.map((item) => <li key={item.key}><span aria-hidden="true" className={`usage-legend-${mark}`} style={{ background: item.color }} />{item.label}</li>)}
  </ul>
}

function TableView({ caption, children }: { caption: string; children: ReactNode }) {
  return <details className="usage-table-view">
    <summary>Show as table<span className="visually-hidden"> · {caption}</span></summary>
    <KeyboardScrollable as="div" className="usage-table-scroll" label={caption}>
      <table className="devices-table usage-table"><caption className="visually-hidden">{caption}</caption>{children}</table>
    </KeyboardScrollable>
  </details>
}

export type StackedPoint = { start: number; segments: StackSegment[] }

/** Stacked columns over time, one column per bucket with calls; segments bottom to top in series order. */
export function StackedColumnChart({ label, series, points, domain, format, formatAxis = format, totalLabel = 'Total' }: {
  label: string
  series: readonly ChartSeries[]
  points: readonly StackedPoint[]
  domain: Domain
  format: (value: number) => string
  formatAxis?: (value: number) => string
  totalLabel?: string
}) {
  const [box, width] = useWidth()
  const { active, setActive, onKeyDown, onFocus, onBlur } = useActivePoint(points.length)
  const scale = timeScale(domain, points.map((point) => point.start), width)
  const stacks = points.map((point) => stackExtents(point.segments))
  const max = Math.max(0, ...stacks.map((stack) => stack.at(-1)?.top ?? 0))
  const ticks = niceTicks(max)
  const top = ticks.at(-1)!
  const y = (value: number) => TOP + PLOT_HEIGHT - (value / top) * PLOT_HEIGHT
  const gap = scale.slot >= 6 ? 2 : 1
  const columnWidth = Math.max(1, Math.min(24, scale.slot - gap))
  const center = (start: number) => scale.x(start + scale.size / 2)
  const dates = axisDateFormat(domain.to - domain.from, domain.timeZone)
  const timeAxis = { x: scale.x, ticks: timeTicks(scale.from, scale.to, Math.max(2, Math.floor((width - LEFT - RIGHT) / 90))), label: (time: number) => dates.format(time) }
  const shownPoint = active === null ? null : points[active] ?? null
  const shownStack = active === null ? null : stacks[active] ?? null
  return <div className="usage-chart">
    {series.length > 1 && <Legend series={series} />}
    <div className="usage-chart-box" ref={box}>
      <svg aria-label={`${label}. Use the arrow keys for each period, or show the table.`} className="usage-chart-svg" height={HEIGHT}
        onBlur={onBlur} onFocus={onFocus} onKeyDown={onKeyDown}
        onPointerLeave={() => setActive(null)} onPointerMove={(event) => setActive(nearest(points, center, pointerX(event)))}
        role="img" tabIndex={points.length > 0 ? 0 : -1} viewBox={`0 0 ${width} ${HEIGHT}`} width={width}>
        <Axes format={formatAxis} ticks={ticks} timeAxis={timeAxis} width={width} y={y} />
        {stacks.map((stack, index) => {
          const point = points[index]!
          const left = center(point.start) - columnWidth / 2
          const visible = stack.filter((segment) => segment.top > segment.bottom)
          return <g className={active !== null && active !== index ? 'usage-chart-dim' : undefined} key={point.start}>
            {visible.map((segment, at) => {
              const color = series.find((item) => item.key === segment.key)?.color
              const last = at === visible.length - 1
              const top = y(segment.top) + (last ? 0 : gap)
              const height = Math.max(0, y(segment.bottom) - top)
              return height > 0 ? <path d={columnPath(left, top, columnWidth, height, last ? 4 : 0)} fill={color} key={segment.key} /> : null
            })}
          </g>
        })}
        {shownPoint && <line className="usage-chart-crosshair" x1={center(shownPoint.start)} x2={center(shownPoint.start)} y1={TOP} y2={TOP + PLOT_HEIGHT} />}
      </svg>
      {shownPoint && shownStack && <Tooltip left={center(shownPoint.start)} rows={[
        ...[...shownStack].reverse().map((segment) => {
          const item = series.find((entry) => entry.key === segment.key)
          return { key: segment.key, color: item?.color ?? '', label: item?.label ?? segment.key, value: format(segment.value) }
        }),
        ...(series.length > 1 ? [{ key: 'total', label: totalLabel, value: format(shownStack.at(-1)?.top ?? 0) }] : []),
      ]} title={bucketLabel(shownPoint.start, domain.bucket, domain.timeZone)} width={width} />}
    </div>
    <TableView caption={label}>
      <thead><tr><th scope="col">Period</th>{series.map((item) => <th key={item.key} scope="col">{item.label}</th>)}{series.length > 1 && <th scope="col">{totalLabel}</th>}</tr></thead>
      <tbody>{points.map((point, index) => <tr key={point.start}>
        <th scope="row">{bucketLabel(point.start, domain.bucket, domain.timeZone)}</th>
        {series.map((item) => <td data-label={item.label} key={item.key}>{format(point.segments.find((segment) => segment.key === item.key)?.value ?? 0)}</td>)}
        {series.length > 1 && <td data-label={totalLabel}>{format(stacks[index]?.at(-1)?.top ?? 0)}</td>}
      </tr>)}</tbody>
    </TableView>
  </div>
}

export type RangePoint = { start: number; stat: UsageStat }

/** Per-bucket lowest-to-highest band with the mean as a line; a bucket with no neighbour is a short range bar and a dot. */
export function RangeBandChart({ label, color, points, domain, format, unit }: {
  label: string
  color: string
  points: readonly RangePoint[]
  domain: Domain
  format: (value: number) => string
  unit: string
}) {
  const [box, width] = useWidth()
  const clipId = useId()
  const { active, setActive, onKeyDown, onFocus, onBlur } = useActivePoint(points.length)
  const scale = timeScale(domain, points.map((point) => point.start), width)
  const ticks = niceTicks(Math.max(0, ...points.map((point) => point.stat.max)))
  const top = ticks.at(-1)!
  const y = (value: number) => TOP + PLOT_HEIGHT - (value / top) * PLOT_HEIGHT
  const center = (start: number) => scale.x(start + scale.size / 2)
  const dates = axisDateFormat(domain.to - domain.from, domain.timeZone)
  const timeAxis = { x: scale.x, ticks: timeTicks(scale.from, scale.to, Math.max(2, Math.floor((width - LEFT - RIGHT) / 90))), label: (time: number) => dates.format(time) }
  const runs = contiguousRuns(points, domain.bucket)
  const shown = active === null ? null : points[active] ?? null
  const barWidth = Math.max(2, Math.min(8, scale.slot - 2))
  return <div className="usage-chart">
    <p className="usage-chart-key"><span aria-hidden="true" className="usage-legend-line" style={{ background: color }} />Mean
      <span aria-hidden="true" className="usage-legend-band" style={{ background: color }} />Lowest to highest call</p>
    <div className="usage-chart-box" ref={box}>
      <svg aria-label={`${label}. Use the arrow keys for each period, or show the table.`} className="usage-chart-svg" height={HEIGHT}
        onBlur={onBlur} onFocus={onFocus} onKeyDown={onKeyDown}
        onPointerLeave={() => setActive(null)} onPointerMove={(event) => setActive(nearest(points, center, pointerX(event)))}
        role="img" tabIndex={points.length > 0 ? 0 : -1} viewBox={`0 0 ${width} ${HEIGHT}`} width={width}>
        <defs><clipPath id={clipId}><rect height={PLOT_HEIGHT + 8} width={width - LEFT - RIGHT + 8} x={LEFT - 4} y={TOP - 4} /></clipPath></defs>
        <Axes format={format} ticks={ticks} timeAxis={timeAxis} width={width} y={y} />
        <g clipPath={`url(#${clipId})`}>
          {runs.map((run) => {
            const first = run[0]!
            if (run.length === 1) return <g key={first.start}>
              <rect className="usage-band" fill={color} height={Math.max(2, y(first.stat.min) - y(first.stat.max))} rx={2} width={barWidth}
                x={center(first.start) - barWidth / 2} y={y(first.stat.max)} />
              <circle className="usage-dot" cx={center(first.start)} cy={y(first.stat.mean)} fill={color} r={4} />
            </g>
            const upper = run.map((point) => `${center(point.start)},${y(point.stat.max)}`)
            const lower = run.map((point) => `${center(point.start)},${y(point.stat.min)}`).reverse()
            return <g key={first.start}>
              <polygon className="usage-band" fill={color} points={[...upper, ...lower].join(' ')} />
              <polyline className="usage-mean" fill="none" points={run.map((point) => `${center(point.start)},${y(point.stat.mean)}`).join(' ')} stroke={color} />
            </g>
          })}
        </g>
        {shown && <>
          <line className="usage-chart-crosshair" x1={center(shown.start)} x2={center(shown.start)} y1={TOP} y2={TOP + PLOT_HEIGHT} />
          <circle className="usage-dot" cx={center(shown.start)} cy={y(shown.stat.mean)} fill={color} r={4} />
        </>}
      </svg>
      {shown && <Tooltip left={center(shown.start)} rows={[
        { key: 'max', label: `highest ${unit}`, value: format(shown.stat.max) },
        { key: 'mean', color, label: `mean ${unit}`, value: format(shown.stat.mean) },
        { key: 'min', label: `lowest ${unit}`, value: format(shown.stat.min) },
        { key: 'count', label: shown.stat.count === 1 ? 'call measured' : 'calls measured', value: shown.stat.count.toLocaleString() },
      ]} title={bucketLabel(shown.start, domain.bucket, domain.timeZone)} width={width} />}
    </div>
    <TableView caption={label}>
      <thead><tr><th scope="col">Period</th><th scope="col">Lowest</th><th scope="col">Mean</th><th scope="col">Highest</th><th scope="col">Calls measured</th></tr></thead>
      <tbody>{points.map((point) => <tr key={point.start}>
        <th scope="row">{bucketLabel(point.start, domain.bucket, domain.timeZone)}</th>
        <td data-label="Lowest">{format(point.stat.min)}</td><td data-label="Mean">{format(point.stat.mean)}</td><td data-label="Highest">{format(point.stat.max)}</td><td data-label="Calls measured">{point.stat.count.toLocaleString()}</td>
      </tr>)}</tbody>
    </TableView>
  </div>
}
