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
          setExecJobError('Cancellation was acknowledged, but scheduling metadata was invalid. Waiting for canonical state; do not repeat the cancellation.')
          setExecJobNotice({ conversationId, jobId: job.id, text: 'Cancellation was acknowledged; invalid returned scheduling metadata was discarded. The command was not replayed.' })
        }
      }
    } catch (reason) {
      if (selectedConversationIdRef.current === conversationId) {
        const conflict = reason instanceof ApiError && reason.status === 409
        if (conflict) {
          setExecJobError('This job is already terminal. Refreshing its durable state…')
          try {
            const durable = decodeExecJobScheduling(await api<unknown>(execJobDetailPath(conversationId, job.id)))
            if (selectedConversationIdRef.current === conversationId) {
              if (durable.id !== job.id) throw new ExecJobSchedulingDecodeError()
              setExecJobs((current) => reconcileExecJobs(current, [durable]))
              setExecJobError(null)
              setExecJobNotice({ conversationId, jobId: job.id, text: 'This job is already terminal. Its durable state was refreshed.' })
            }
          } catch (refreshReason) {
            if (selectedConversationIdRef.current === conversationId)
              setExecJobError(`This job is already terminal, but canonical state refresh failed: ${refreshReason instanceof Error ? refreshReason.message : 'unavailable'}. The cancellation was not repeated.`)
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
      setExecJobNotice({ conversationId, jobId: job.id, text: 'Settlement request acknowledged; refreshing canonical process state. The command was not replayed.' })
      if (!isRecord(result) || result.jobId !== job.id || result.settlementConfirmed !== true)
        throw new Error('Settlement request was acknowledged, but its confirmation metadata is invalid. Refresh canonical state; do not repeat automatically.')
      setExecJobNotice({ conversationId, jobId: job.id, text: 'Process settlement confirmed. The command was not replayed.' })
      try {
        const receipt = decodeExecJobScheduling(await api<unknown>(execJobDetailPath(conversationId, job.id)))
        if (selectedConversationIdRef.current !== conversationId) return
        if (receipt.id !== job.id) throw new ExecJobSchedulingDecodeError()
        setExecJobs((current) => reconcileExecJobs(current, [receipt]))
      } catch (reason) {
        if (selectedConversationIdRef.current === conversationId)
          setExecJobError(`Process settlement was confirmed, but canonical state refresh failed: ${reason instanceof Error ? reason.message : 'unavailable'}. The command was not replayed.`)
      }
    } catch (reason) {
      if (selectedConversationIdRef.current === conversationId)
        setExecJobError(reason instanceof Error ? reason.message : 'Process settlement could not be confirmed; its capacity lease remains held.')
    } finally {
      if (selectedConversationIdRef.current === conversationId) setCancellingExecJobId(null)
    }
  }

  return { cancelExecJob, settleExecJob }
}
