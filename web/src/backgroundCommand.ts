import { createContext } from 'react'
import type { ExecJob, ExecJobStatus, ToolExecution } from './appTypes.ts'
import type { ExecJobNotice } from './execJobActions.ts'
import { execJobStatuses } from './execJobScheduling.ts'
import { isRecord } from './jsonValues.ts'

/** How a command stands that moved to the background while its call ran (MovedCommandResponse on the server). */
export type MovedCommand = { status: ExecJobStatus; exitCode: number | null; completedAt: string | null }

export const isMovedCommand = (value: unknown): value is MovedCommand =>
  isRecord(value) && typeof value.status === 'string' && execJobStatuses.has(value.status)
  && (value.exitCode === null || typeof value.exitCode === 'number' && Number.isInteger(value.exitCode))
  && (value.completedAt === null || typeof value.completedAt === 'string' && Number.isFinite(Date.parse(value.completedAt)))

/** Buffered snapshots can predate the end already known. */
export const latestMovedCommand = (known: MovedCommand | undefined, update: MovedCommand | undefined): MovedCommand | undefined =>
  known && (!update || known.completedAt !== null && update.completedAt === null) ? known : update

/** The calls with the state of their jobs, which has the call's ID. The live snapshot lists the newest calls only, and a long
 * command's call can be older than those. */
export function withMovedCommandJobs<T extends Pick<ToolExecution, 'id' | 'background'>>(tools: T[], jobs: readonly ExecJob[]): T[] {
  if (!tools.some((tool) => tool.background && tool.background.completedAt === null)) return tools
  const byId = new Map(jobs.map((job) => [job.id, job]))
  let changed = false
  const updated = tools.map((tool) => {
    const job = tool.background && tool.background.completedAt === null ? byId.get(tool.id) : undefined
    if (!job || job.completedAt === null) return tool
    changed = true
    return { ...tool, background: { status: job.status, exitCode: job.exitCode, completedAt: job.completedAt } }
  })
  return changed ? updated : tools
}

/** What the selected conversation's transcript offers for its commands; null in any other transcript. */
export type BackgroundCommandActions = {
  conversationId: string
  cancel: (jobId: string) => void
  cancellingJobId: string | null
  notice: ExecJobNotice | null
}
export const BackgroundCommandContext = createContext<BackgroundCommandActions | null>(null)

export const backgroundMovePath = (conversationId: string, executionId: string) =>
  `/api/conversations/${encodeURIComponent(conversationId)}/tool-executions/${encodeURIComponent(executionId)}/background`
