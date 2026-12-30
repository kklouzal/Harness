import { AcknowledgedResponseError, ApiError, api as defaultApi } from './appApi.ts'
import type { ExecJob } from './appTypes.ts'
import { decodeExecJobScheduling, ExecJobSchedulingDecodeError } from './execJobScheduling.ts'
import { canCancelExecJob, execJobDetailPath, reconcileExecJobs, requestExecJobCancellation, requestExecJobSettlement } from './execJobs.ts'
import { isRecord } from './jsonValues.ts'

export type ExecJobAction = { conversationId: string; jobId: string }
export type ExecJobNotice = ExecJobAction & { text?: string; error?: string }

/** Keep an action's result with its row. If it dropped out of the live list, identify it explicitly. */
export function execJobNoticeForSelection(notice: ExecJobNotice | null, conversationId: string | null,
  selectedJobId: string | null, jobs: readonly ExecJob[]): ExecJobNotice | null {
  if (!notice || notice.conversationId !== conversationId) return null
  if (jobs.some(job => job.id === notice.jobId)) return selectedJobId === notice.jobId ? notice : null
  const prefix = `Job ${notice.jobId} (no longer listed): `
  return { ...notice, ...(notice.text && { text: prefix + notice.text }), ...(notice.error && { error: prefix + notice.error }) }
}

/** State seams of the chat owner that background-job actions read and write. */
type ExecJobActionEnvironment = {
  selectedConversationId: string | null
  cancellingExecJobId: string | null
  selectedConversationIdRef: { readonly current: string | null }
  execJobActionRef: { current: ExecJobAction | null }
  setCancellingExecJobId: (value: string | null) => void
  setExecJobNotice: (value: ExecJobNotice | null) => void
  setExecJobs: (update: (current: ExecJob[]) => ExecJob[]) => void
  api: typeof defaultApi
}

export function createExecJobActions(environment: ExecJobActionEnvironment) {
  const {
    selectedConversationId, cancellingExecJobId, selectedConversationIdRef, execJobActionRef,
    setCancellingExecJobId, setExecJobNotice, setExecJobs, api,
  } = environment

  async function run(jobId: string, operation: 'cancel' | 'settle') {
    const conversationId = selectedConversationId
    if (!conversationId || selectedConversationIdRef.current !== conversationId || cancellingExecJobId || execJobActionRef.current) return
    // Claim synchronously before the first await. The owner revokes this exact request on
    // navigation or reload, even if the user returns to the same conversation and job.
    const action = { conversationId, jobId }
    execJobActionRef.current = action
    const current = () => execJobActionRef.current === action && selectedConversationIdRef.current === conversationId
    const publish = (receipt: ExecJob) => setExecJobs(jobs => reconcileExecJobs(jobs, [receipt]))
    setCancellingExecJobId(jobId)
    setExecJobNotice(operation === 'settle' ? { ...action, text: 'Checking that the command’s processes have stopped…' } : null)
    try {
      let text: string
      if (operation === 'settle') {
        const result = await requestExecJobSettlement<unknown>(api, conversationId, jobId)
        if (!current()) return
        if (!isRecord(result) || result.jobId !== jobId || result.settlementConfirmed !== true)
          throw new Error('The server answered without confirming that the processes stopped. Look at the job again before retrying.')
        text = 'Process settlement confirmed: the command’s processes have stopped and its capacity is free. The command was not run again.'
      } else {
        try {
          const cancelled = await requestExecJobCancellation<unknown>(api, conversationId, jobId)
          if (!current()) return
          const receipt = decodeExecJobScheduling(cancelled)
          if (receipt.id !== jobId || receipt.status !== 'cancelled') throw new ExecJobSchedulingDecodeError()
          publish(receipt)
          return
        } catch (reason) {
          if (!current()) return
          if (reason instanceof ExecJobSchedulingDecodeError || reason instanceof AcknowledgedResponseError) {
            const receipt = reason instanceof ExecJobSchedulingDecodeError ? reason.receipt : null
            const confirmed = receipt?.id === jobId && receipt.status === 'cancelled'
            if (confirmed) publish(receipt)
            setExecJobNotice({ ...action,
              ...(confirmed && { text: 'The cancellation was accepted. The command was not run again.' }),
              error: confirmed
                ? 'Job scheduling details are unavailable. The cancellation was accepted, so do not cancel it again.'
                : 'The cancellation was accepted, but the server’s reply about this job could not be read. Wait for the job to update and do not cancel it again.' })
            return
          }
          if (!(reason instanceof ApiError && reason.status === 409)) throw reason
          text = 'This job had already ended. Reading its final state…'
        }
      }

      // Only a confirmed settlement or a cancellation conflict needs a follow-up GET.
      // A failed read cannot undo a confirmed write or justify replaying it.
      setExecJobNotice({ ...action, text })
      try {
        const receipt = decodeExecJobScheduling(await api<unknown>(execJobDetailPath(conversationId, jobId)))
        if (!current()) return
        if (receipt.id !== jobId || canCancelExecJob(receipt.status)) throw new ExecJobSchedulingDecodeError()
        publish(receipt)
        if (operation === 'cancel') setExecJobNotice({ ...action, text: 'This job had already ended; its final state is shown.' })
      } catch (reason) {
        if (!current()) return
        const detail = reason instanceof Error ? reason.message : 'unavailable'
        setExecJobNotice(operation === 'settle'
          ? { ...action, text, error: `The processes are confirmed stopped, but the job’s state could not be read again: ${detail}. The command was not run again.` }
          : { ...action, error: `This job had already ended, but its final state could not be read: ${detail}. It was not cancelled a second time.` })
      }
    } catch (reason) {
      if (current()) setExecJobNotice({ ...action, error: reason instanceof Error ? reason.message : operation === 'cancel'
        ? 'Could not cancel background job.'
        : 'The processes could not be confirmed stopped; the job keeps counting against the capacity limit until they are.' })
    } finally {
      if (current()) {
        execJobActionRef.current = null
        setCancellingExecJobId(null)
      }
    }
  }

  return { cancelExecJob: (job: Pick<ExecJob, 'id'>) => run(job.id, 'cancel'), settleExecJob: (job: ExecJob) => run(job.id, 'settle') }
}
