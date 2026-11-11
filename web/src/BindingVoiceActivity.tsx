// The voice binding's recent activity, read when the binding is shown and on Refresh (docs/channels.md#voice-activity-log).
import { useEffect, useState } from 'react'
import { WorkspaceSurfaceHeader } from './AppPrimitives.tsx'
import { workspaceClasses } from './viewArchitecture.ts'
import { formatDateTime } from './dateTime.ts'
import { decodeVoiceActivity, voiceActivityNeedsAttention, voiceActivitySummary, voicePauseSummary, type VoiceActivity, type VoicePauseSummary } from './bindingVoiceActivity.ts'

export function BindingVoiceActivity({ bindingId, agentName, active, request }: {
  bindingId: string
  agentName: string
  active: boolean
  request: <T>(path: string, init?: RequestInit) => Promise<T>
}) {
  const [state, setState] = useState<{ bindingId: string; activity: VoiceActivity[]; retentionDays: number; pauses: VoicePauseSummary } | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [loading, setLoading] = useState(false)
  const [refresh, setRefresh] = useState(0)
  useEffect(() => {
    if (!active) return
    const controller = new AbortController()
    setLoading(true)
    setError(null)
    void request<unknown>(`/api/channel-bindings/${encodeURIComponent(bindingId)}/voice/activity`, { signal: controller.signal })
      .then(decodeVoiceActivity).then((value) => {
        if (!controller.signal.aborted) setState({ bindingId, ...value })
      }).catch((reason) => {
        if (!controller.signal.aborted) setError(reason instanceof Error ? reason.message : 'Voice activity could not be read.')
      }).finally(() => { if (!controller.signal.aborted) setLoading(false) })
    return () => controller.abort()
  }, [active, bindingId, request, refresh])
  const shown = state?.bindingId === bindingId ? state : null
  const pauses = shown ? voicePauseSummary(shown.pauses, shown.retentionDays) : null
  return <section aria-labelledby="binding-voice-activity-title" className={`${workspaceClasses.surface} binding-voice-activity`}>
    <WorkspaceSurfaceHeader headingLevel="h3" title="Recent voice activity" titleId="binding-voice-activity-title"
      description="What became of what was said in this room and of each reply, newest first. Nothing that was said is shown. Very short sounds are dropped before they are transcribed and do not appear."
      actions={<button disabled={loading} onClick={() => setRefresh((value) => value + 1)} type="button">Refresh activity</button>} />
    {error && <p className="error" role="status">Voice activity could not be read: {error}</p>}
    {!shown && !error && <p className="muted" role="status">Loading voice activity…</p>}
    {pauses && <p className="muted">{pauses}</p>}
    {shown && shown.activity.length === 0 && <p className="muted">Nothing has been heard or said in this room in the last {shown.retentionDays} days.</p>}
    {shown && shown.activity.length > 0 && <ul aria-label="Recent voice activity" className="binding-voice-activity-list">
      {shown.activity.map((entry) => <li className={voiceActivityNeedsAttention(entry) ? 'needs-attention' : undefined} key={entry.id}>
        <span>{voiceActivitySummary(entry, agentName)}</span>
        <small><time dateTime={entry.at}>{formatDateTime(entry.at)}</time>{entry.transcriptionMs !== null ? ` · transcribed in ${(entry.transcriptionMs / 1000).toFixed(1)} s` : ''}</small>
      </li>)}
    </ul>}
  </section>
}
