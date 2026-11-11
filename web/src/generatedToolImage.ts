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
  const source = sessionResourceUrl(`/api/tool-executions/${encodeURIComponent(tool.id)}/image`)
  return createElement('a', { className: 'attachment-image-link', href: source, target: '_blank', rel: 'noopener noreferrer',
    title: 'Open the generated image at full size in a new tab' },
  createElement('img', { className: 'attachment-image', alt: 'Generated image', loading: 'lazy', src: source, onError: () => setFailed(true) }))
}

// A call that finished longer ago than this was not seen live: a reconnect's snapshot, not the run, reported it.
const liveCompletionMilliseconds = 30_000

/**
 * The clip a generate_audio call made, shown inline in the transcript at the call: the clip plays where the agent called
 * the tool, between what it wrote before and after (the message it is published on does not repeat it: ChatTranscript).
 * It starts by itself only when this transcript saw the call finish just now (a live run, not a reconnect's snapshot of a
 * call that finished while away), while the page is visible; history never plays by itself. Clips of one run play one
 * after another, as in voice: a clip whose call finished while an earlier one plays starts when that one ends. A browser
 * that refuses to autoplay leaves the visible player.
 */
export function GeneratedToolAudio({ tool }: { tool: Pick<ToolExecution, 'id' | 'providerToolName' | 'status' | 'completedAt'> }) {
  const [failed, setFailed] = useState(false)
  const live = useRef(tool.status !== 'succeeded')
  const audio = useRef<HTMLAudioElement | null>(null)
  useEffect(() => {
    if (tool.status !== 'succeeded' || !live.current) return
    live.current = false
    const element = audio.current
    // A client clock behind the server's makes the age negative: still live.
    const age = Date.now() - Date.parse(tool.completedAt ?? '')
    if (!element || document.visibilityState !== 'visible' || !(age <= liveCompletionMilliseconds)) return
    // A refused autoplay (no user gesture yet) is the browser's policy, not a failure: the player stays.
    const start = () => {
      delete element.dataset.autoplay
      if (element.isConnected) element.play().catch(() => {})
    }
    // The nearest earlier clip still playing or waiting its turn (transcript order is document order).
    const clips = [...document.querySelectorAll<HTMLAudioElement>('audio.generated-audio')]
    const earlier = clips.slice(0, clips.indexOf(element)).reverse()
      .find((other) => other.dataset.autoplay === 'queued' || (!other.paused && !other.ended))
    if (!earlier) { start(); return }
    element.dataset.autoplay = 'queued'
    earlier.addEventListener('ended', start, { once: true })
  }, [tool.status, tool.completedAt])
  if (tool.providerToolName !== 'generate_audio' || tool.status !== 'succeeded') return null
  if (failed) return createElement('p', { className: 'tool-phase-note' }, 'Generated audio is unavailable.')
  return createElement('audio', {
    ref: audio, className: 'attachment-audio generated-audio', 'aria-label': 'Generated audio', controls: true, preload: 'metadata',
    src: sessionResourceUrl(`/api/tool-executions/${encodeURIComponent(tool.id)}/audio`),
    onError: () => setFailed(true),
  })
}
