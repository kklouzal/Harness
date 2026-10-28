import {
  LANGUAGE_SERVER_CHECK,
  type ProblemCheck, type ProblemCheckStatus, type ProblemFile, type ProblemSeverity, type ProblemsAnalysis, type ProblemTotals,
} from './codingApi.ts'
import type { Tone } from './codingModel.ts'

// Pure presentation rules of the inspector's Problems pane (project-wide diagnostics), unit-tested in
// problemsModel.test.ts. Only the pane imports them, so they stay in its code-split chunk (CodingViews).

/**
 * Appends a further page of the same analysis to the problems already shown. Pages follow the
 * server's (path, line, column) order, so a file split across the page boundary continues in its
 * group; a problem already shown (by id) is not repeated.
 */
export function appendProblemPage(shown: readonly ProblemFile[], page: readonly ProblemFile[]): ProblemFile[] {
  const files = shown.map(file => ({ path: file.path, problems: [...file.problems] }))
  const byPath = new Map(files.map(file => [file.path, file]))
  const seen = new Set(files.flatMap(file => file.problems.map(problem => problem.id)))
  for (const file of page) {
    const problems = file.problems.filter(problem => !seen.has(problem.id))
    problems.forEach(problem => seen.add(problem.id))
    if (problems.length === 0) continue
    const existing = byPath.get(file.path)
    if (existing) existing.problems.push(...problems)
    else { const added = { path: file.path, problems }; files.push(added); byPath.set(file.path, added) }
  }
  return files
}

/** Counted names and the short label of a problem's severity badge. */
export const problemSeverityLabel: Record<ProblemSeverity, { one: string; many: string; badge: string; tone: Tone }> = {
  error: { one: 'error', many: 'errors', badge: 'Error', tone: 'danger' }, warning: { one: 'warning', many: 'warnings', badge: 'Warning', tone: 'warning' },
  information: { one: 'information', many: 'information', badge: 'Info', tone: 'info' }, hint: { one: 'hint', many: 'hints', badge: 'Hint', tone: 'neutral' },
}

/** "3 errors · 1 warning", every severity with problems; empty when there are none. */
export function problemTotalsText(totals: ProblemTotals): string {
  return (Object.keys(problemSeverityLabel) as ProblemSeverity[]).filter(severity => totals[severity] > 0)
    .map(severity => `${totals[severity].toLocaleString('en-US')} ${totals[severity] === 1 ? problemSeverityLabel[severity].one : problemSeverityLabel[severity].many}`)
    .join(' · ')
}

export const problemTotal = (totals: ProblemTotals) => totals.error + totals.warning + totals.information + totals.hint

/** "12:5", "12" (no column) or null (no position); positions are 1-based, 0 is none. */
export const problemPosition = (line: number, column: number): string | null =>
  line === 0 ? null : column === 0 ? String(line) : `${line}:${column}`

/** The analysis's freshness line: whether its results still describe the files. */
export function problemsFreshness(analysis: ProblemsAnalysis, checks: readonly ProblemCheck[]): { tone: Tone; text: string } {
  if (analysis.state === 'current') return { tone: 'positive', text: 'Current' }
  if (analysis.filesChangedSince) return { tone: 'warning', text: 'Stale — files changed since' }
  const older = checks.filter(check => !check.current).length
  return { tone: 'warning', text: older === 0 ? 'Stale' : older === 1 ? 'Stale — 1 check is not current' : `Stale — ${older} checks are not current` }
}

const relativeUnits: readonly [Intl.RelativeTimeFormatUnit, number][] = [['day', 86_400_000], ['hour', 3_600_000], ['minute', 60_000]]

/** "just now", "5 minutes ago", "2 days ago" (English, as the rest of the UI). */
export function relativeAge(at: string, now: number): string {
  const elapsed = now - Date.parse(at)
  if (!Number.isFinite(elapsed) || elapsed < 60_000) return 'just now'
  const [unit, size] = relativeUnits.find(([, size]) => elapsed >= size)!
  return new Intl.RelativeTimeFormat('en-US', { numeric: 'always' }).format(-Math.floor(elapsed / size), unit)
}

/** The check's name as listed: the language servers' known diagnostics, or the pack's named check. */
export const problemCheckName = (check: Pick<ProblemCheck, 'pack' | 'check'>) =>
  check.check === LANGUAGE_SERVER_CHECK ? `${check.pack} · language servers` : `${check.pack} · ${check.check}`

export const problemCheckStatusLabel: Record<ProblemCheckStatus, { label: string; tone: Tone }> = {
  ok: { label: 'OK', tone: 'positive' }, timeout: { label: 'Timed out', tone: 'warning' }, failed: { label: 'Failed', tone: 'danger' },
  unavailable: { label: 'Unavailable', tone: 'warning' }, skipped: { label: 'Skipped', tone: 'neutral' },
}

/** The secondary facts of a check: what its results cover and whether they are current or cut. */
export function problemCheckNotes(check: ProblemCheck): string[] {
  const notes: string[] = []
  if (check.coverage === 'open_files') notes.push('open files only')
  else if (check.coverage === 'files') notes.push('some files only')
  if (check.analyzedFiles !== null) notes.push(`${check.analyzedFiles.toLocaleString('en-US')} ${check.analyzedFiles === 1 ? 'file' : 'files'}`)
  if (check.truncated) notes.push('results cut at the limit')
  if (check.analyzedAt === null) notes.push('no results yet')
  else if (!check.current) notes.push('older results')
  return notes
}
