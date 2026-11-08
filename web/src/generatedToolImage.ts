import { createElement, useEffect, useRef, useState } from 'react'
import type { ToolExecution } from './appTypes.ts'
import { sessionResourceUrl } from './sessionTransport.ts'

export function GeneratedToolImage({ tool, expanded }: {
  tool: Pick<ToolExecution, 'id' | 'providerToolName' | 'status'>
  expanded: boolean
}) {
  const [failed, setFailed] = useState(false)
  if (!expanded || tool.providerToolName !== 'image_generate' || tool.status !== 'succeeded') return null
  if (failed) return createElement('p', { className: 'tool-phase-note' }, 'Generated image preview is unavailable.')
  return createElement('img', {
    className: 'attachment-image', alt: 'Generated image', loading: 'lazy',
    src: sessionResourceUrl(`/api/tool-executions/${encodeURIComponent(tool.id)}/image`),
    onError: () => setFailed(true),
  })
}

/**
 * The clip a generate_audio call made, shown inline in the transcript at the call: the clip plays where the agent called
 * the tool, between what it wrote before and after (the message it is published on does not repeat it: ChatTranscript).
 * It starts by itself only when this transcript saw the call finish, that is a live run, while the page is visible;
 * history never plays by itself. A browser that refuses to autoplay leaves the visible player.
 */
export function GeneratedToolAudio({ tool }: { tool: Pick<ToolExecution, 'id' | 'providerToolName' | 'status'> }) {
  const [failed, setFailed] = useState(false)
  const live = useRef(tool.status !== 'succeeded')
  const audio = useRef<HTMLAudioElement | null>(null)
  useEffect(() => {
    if (tool.status !== 'succeeded' || !live.current) return
    live.current = false
    if (document.visibilityState !== 'visible') return
    // A refused autoplay (no user gesture yet) is the browser's policy, not a failure: the player stays.
    audio.current?.play().catch(() => {})
  }, [tool.status])
  if (tool.providerToolName !== 'generate_audio' || tool.status !== 'succeeded') return null
  if (failed) return createElement('p', { className: 'tool-phase-note' }, 'Generated audio is unavailable.')
  return createElement('audio', {
    ref: audio, className: 'attachment-audio generated-audio', 'aria-label': 'Generated audio', controls: true, preload: 'metadata',
    src: sessionResourceUrl(`/api/tool-executions/${encodeURIComponent(tool.id)}/audio`),
    onError: () => setFailed(true),
  })
}
