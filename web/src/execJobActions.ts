import { ApiError, api as defaultApi } from './appApi.ts'
import type { ExecJob } from './appTypes.ts'
import { decodeExecJobScheduling, ExecJobSchedulingDecodeError } from './execJobScheduling.ts'
import { execJobDetailPath, reconcileExecJobs, requestExecJobCancellation, requestExecJobSettlement } from './execJobs.ts'
import { isRecord } from './jsonValues.ts'

export type ExecJobNotice = { conversationId: string; jobId: string; text: string }

/** State seams of the chat owner that background-job actions read and write. */
export type ExecJobActionEnvironment = {
  selectedConversationId: string | null
  cancellingExecJobId: string | null
  selectedConversationIdRef: { readonly current: string | null }
  setCancellingExecJobId: (value: string | null) => void
  setExecJobError: (value: string | null) => void
  setExecJobNotice: (value: ExecJobNotice | null) => void
  setExecJobs: (update: (current: ExecJob[]) => ExecJob[]) => void
  api: typeof defaultApi
}

/**
 * Cancellation and process settlement for the selected conversation's jobs.
 * Each acknowledged write is sent once; results are applied only while the same
 * conversation stays selected, and failed refreshes never replay the write.
 */
export function createExecJobActions(environment: ExecJobActionEnvironment) {
  const {
    selectedConversationId, cancellingExecJobId, selectedConversationIdRef, setCancellingExecJobId,
    setExecJobError, setExecJobNotice, setExecJobs, api,
  } = environment

  async function cancelExecJob(job: ExecJob) {
    if (!selectedConversationId || cancellingExecJobId) return
    const conversationId = selectedConversationId
    setCancellingExecJobId(job.id)
    setExecJobError(null)
    setExecJobNotice(null)
    try {
      const cancelled = await requestExecJobCancellation<ExecJob>(api, conversationId, job.id)
      if (selectedConversationIdRef.current === conversationId) {
        try {
          const receipt = decodeExecJobScheduling(cancelled)
          if (receipt.id !== job.id) throw new ExecJobSchedulingDecodeError()
          setExecJobs((current) => reconcileExecJobs(current, [receipt]))
        } catch (reason) {
          if (!(reason instanceof ExecJobSchedulingDecodeError)) throw reason
          if (reason.receipt?.id === job.id && reason.receipt.status === 'cancelled')
            setExecJobs((current) => reconcileExecJobs(current, [reason.receipt!]))
          setExecJobError('The cancellation was accepted, but the server’s reply about this job could not be read. Its state updates by itself; do not cancel it again.')
          setExecJobNotice({ conversationId, jobId: job.id, text: 'The cancellation was accepted. The command was not run again.' })
        }
      }
    } catch (reason) {
      if (selectedConversationIdRef.current === conversationId) {
        const conflict = reason instanceof ApiError && reason.status === 409
        if (conflict) {
          setExecJobError('This job had already ended. Reading its final state…')
          try {
            const durable = decodeExecJobScheduling(await api<unknown>(execJobDetailPath(conversationId, job.id)))
            if (selectedConversationIdRef.current === conversationId) {
              if (durable.id !== job.id) throw new ExecJobSchedulingDecodeError()
              setExecJobs((current) => reconcileExecJobs(current, [durable]))
              setExecJobError(null)
              setExecJobNotice({ conversationId, jobId: job.id, text: 'This job had already ended; its final state is shown.' })
            }
          } catch (refreshReason) {
            if (selectedConversationIdRef.current === conversationId)
              setExecJobError(`This job had already ended, but its final state could not be read: ${refreshReason instanceof Error ? refreshReason.message : 'unavailable'}. It was not cancelled a second time.`)
          }
        } else {
          setExecJobError(reason instanceof Error ? reason.message : 'Could not cancel background job.')
        }
      }
    } finally {
      if (selectedConversationIdRef.current === conversationId) setCancellingExecJobId(null)
    }
  }

  async function settleExecJob(job: ExecJob) {
    if (!selectedConversationId || cancellingExecJobId) return
    const conversationId = selectedConversationId
    setCancellingExecJobId(job.id)
    setExecJobError(null)
    setExecJobNotice(null)
    try {
      const result = await requestExecJobSettlement<unknown>(api, conversationId, job.id)
      if (selectedConversationIdRef.current !== conversationId) return
      setExecJobNotice({ conversationId, jobId: job.id, text: 'Checking that the command’s processes have stopped…' })
      if (!isRecord(result) || result.jobId !== job.id || result.settlementConfirmed !== true)
        throw new Error('The server answered without confirming that the processes stopped. Look at the job again before retrying.')
      setExecJobNotice({ conversationId, jobId: job.id, text: 'Process settlement confirmed: the command’s processes have stopped and its capacity is free. The command was not run again.' })
      try {
        const receipt = decodeExecJobScheduling(await api<unknown>(execJobDetailPath(conversationId, job.id)))
        if (selectedConversationIdRef.current !== conversationId) return
        if (receipt.id !== job.id) throw new ExecJobSchedulingDecodeError()
        setExecJobs((current) => reconcileExecJobs(current, [receipt]))
      } catch (reason) {
        if (selectedConversationIdRef.current === conversationId)
          setExecJobError(`The processes are confirmed stopped, but the job’s state could not be read again: ${reason instanceof Error ? reason.message : 'unavailable'}. The command was not run again.`)
      }
    } catch (reason) {
      if (selectedConversationIdRef.current === conversationId)
        setExecJobError(reason instanceof Error ? reason.message : 'The processes could not be confirmed stopped; the job keeps counting against the capacity limit until they are.')
    } finally {
      if (selectedConversationIdRef.current === conversationId) setCancellingExecJobId(null)
    }
  }

  return { cancelExecJob, settleExecJob }
}
