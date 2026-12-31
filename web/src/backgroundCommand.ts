import { createContext, useState } from 'react'
import { ApiError, api } from './appApi.ts'
import type { ExecJob, ExecJobStatus, ToolExecution } from './appTypes.ts'
import type { ExecJobNotice } from './execJobActions.ts'
import { execJobStatuses } from './execJobScheduling.ts'
import { requestExecJobCancellation } from './execJobs.ts'
import { generatedMediaTools } from './generatedToolImage.ts'
import { isRecord } from './jsonValues.ts'

/** How a call stands that runs in the background, moved there or started there (MovedCommandResponse on the server). */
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

/** The calls that may be able to move to the background: commands, on SSH hosts too, pictures and videos in the making, and MCP calls
 * (server__tool). The server knows for each one, so the page asks it. */
export const mayMoveToBackground = (tool: Pick<ToolExecution, 'providerToolName' | 'status'>): boolean => tool.status === 'running'
  && (tool.providerToolName === 'exec' || tool.providerToolName === 'ssh' || generatedMediaTools.has(tool.providerToolName)
    || tool.providerToolName?.includes('__') === true)

/** What a transcript offers for its commands; null in one without controls. */
export type BackgroundCommandActions = {
  conversationId: string
  cancel: (jobId: string) => void
  cancellingJobId: string | null
  notice: ExecJobNotice | null
}
export const BackgroundCommandContext = createContext<BackgroundCommandActions | null>(null)

/** The same for a subagent's transcript, which lists no jobs: the row of a cancelled command shows its end by itself. */
export function useTranscriptBackgroundCommands(conversationId: string): BackgroundCommandActions {
  const [cancellation, setCancellation] = useState<ExecJobNotice & { pending: boolean } | null>(null)
  const current = cancellation?.conversationId === conversationId ? cancellation : null
  const cancel = (jobId: string) => {
    if (current?.pending) return
    const action = { conversationId, jobId }
    setCancellation({ ...action, pending: true })
    requestExecJobCancellation<unknown>(api, conversationId, jobId).then(() => undefined, (reason: unknown) =>
      // It ended first: nothing is left to cancel.
      reason instanceof ApiError && reason.status === 409 ? undefined
        : reason instanceof Error ? reason.message : 'Could not cancel the command.')
      .then((error) => setCancellation((latest) => latest?.conversationId === conversationId && latest.jobId === jobId
        ? { ...action, pending: false, ...(error && { error }) } : latest))
  }
  return { conversationId, cancel, cancellingJobId: current?.pending ? current.jobId : null, notice: current }
}

export const backgroundMovePath = (conversationId: string, executionId: string) =>
  `/api/conversations/${encodeURIComponent(conversationId)}/tool-executions/${encodeURIComponent(executionId)}/background`
