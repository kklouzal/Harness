import { createElement, Fragment, useCallback, useEffect, useRef, useState, type SyntheticEvent } from 'react'
import type { ToolExecution } from './appTypes.ts'
import { AttachToMessage } from './attachableFile.ts'
import { MediaThumbnail } from './mediaThumbnail.ts'
import { sessionResourceUrl } from './sessionTransport.ts'

/** The tools whose result is one picture or video, as the server's preview routes have them (`ImageTools.Names`, `VideoGenerateTool`). */
export const generatedMediaTools: ReadonlyMap<string | null | undefined, 'image' | 'video'> =
  new Map([['image_generate', 'image'], ['image_edit', 'image'], ['image_upscale', 'image'], ['video_generate', 'video']])

/** The picture or video that a call made. */
export function GeneratedToolImage({ tool, expanded }: {
  tool: Pick<ToolExecution, 'id' | 'providerToolName' | 'status'>
  expanded: boolean
}) {
  const [failed, setFailed] = useState(false)
  const retrying = useRef(false)
  const kind = generatedMediaTools.get(tool.providerToolName)
  if (!expanded || !kind || tool.status !== 'succeeded') return null
  const source = sessionResourceUrl(`/api/tool-executions/${encodeURIComponent(tool.id)}/${kind}`)
  if (failed) return unavailable(kind, source, () => { retrying.current = true; setFailed(false) })
  return createElement(MediaThumbnail, { media: { kind, name: `Generated ${kind}`, source, download: source, file: { toolExecutionId: tool.id } }, onError: () => setFailed(true),
    ref: (thumbnail: HTMLButtonElement | null) => {
      if (thumbnail && retrying.current) { retrying.current = false; thumbnail.focus({ preventScroll: true }) }
    } })
}

function unavailable(kind: 'audio' | 'image' | 'video', source: string, retry: () => void) {
  return createElement('p', { className: 'tool-phase-note media-recovery' },
    createElement('span', { role: 'status' }, `Generated ${kind} preview is unavailable.`),
    createElement('button', { type: 'button', className: 'secondary-button', onClick: retry }, 'Retry preview'),
    createElement('a', { href: source, download: true }, `Download generated ${kind}`))
}

// Playback intent belongs to mounted players in one transcript. Native events
// advance the list in transcript order. No listener on an older clip retains a
// detached player. Manual takeover, refusal and removal leave manual controls.
function clearPlayback(history: Element) {
  for (const player of history.querySelectorAll<HTMLAudioElement>('audio.generated-audio[data-playback]'))
    delete player.dataset.playback
}

function advance(history: Element) {
  if (!history.isConnected || document.visibilityState !== 'visible') {
    clearPlayback(history)
    return
  }
  const players = [...history.querySelectorAll<HTMLAudioElement>('audio.generated-audio')]
  if (players.some(player => player.dataset.playback === 'active' || (!player.paused && !player.ended))) return
  const next = players.find(player => player.dataset.playback === 'queued')
  if (!next) return
  next.dataset.playback = 'active'
  void next.play().catch(() => {
    if (next.dataset.playback === 'active') clearPlayback(history)
  })
}

function ended(event: SyntheticEvent<HTMLAudioElement>) {
  const element = event.currentTarget
  delete element.dataset.playback
  const history = element.closest('[data-transcript-history]')
  if (history) advance(history)
}

// A call that finished longer ago than this was not seen live: a reconnect's snapshot reported it.
const liveCompletionMilliseconds = 30_000

/** History and explicit preview retries never autoplay. A live clip that
 * finishes while another plays waits for its end, even if the wait is long. */
export function GeneratedToolAudio({ tool }: { tool: Pick<ToolExecution, 'id' | 'providerToolName' | 'status' | 'completedAt'> }) {
  const [failed, setFailed] = useState(false)
  const live = useRef(tool.status !== 'succeeded')
  const retrying = useRef(false)
  const audio = useRef<HTMLAudioElement | null>(null)
  const bind = useCallback((element: HTMLAudioElement | null) => {
    if (!element) return
    audio.current = element
    if (retrying.current) { retrying.current = false; element.focus({ preventScroll: true }) }
    const history = element.closest('[data-transcript-history]')
    return () => {
      audio.current = null
      if (history && (element.dataset.playback || !element.paused)) clearPlayback(history)
      delete element.dataset.playback
      element.pause()
    }
  }, [])
  useEffect(() => {
    if (tool.status !== 'succeeded' || !live.current) return
    live.current = false
    const element = audio.current
    const history = element?.closest('[data-transcript-history]')
    const age = Date.now() - Date.parse(tool.completedAt ?? '')
    if (!element || !history || !(age <= liveCompletionMilliseconds) || document.visibilityState !== 'visible') return
    element.dataset.playback = 'queued'
    advance(history)
  }, [tool.status, tool.completedAt])
  if (tool.providerToolName !== 'generate_audio' || tool.status !== 'succeeded') return null
  const source = sessionResourceUrl(`/api/tool-executions/${encodeURIComponent(tool.id)}/audio`)
  if (failed) return unavailable('audio', source, () => { retrying.current = true; setFailed(false) })
  return createElement(Fragment, null, createElement('audio', {
    ref: bind, className: 'attachment-audio generated-audio', 'aria-label': 'Generated audio', controls: true, preload: 'metadata',
    src: source, onEnded: ended,
    onPlay: (event: SyntheticEvent<HTMLAudioElement>) => {
      const element = event.currentTarget
      const history = element.closest('[data-transcript-history]')
      if (history && element.dataset.playback === 'queued') clearPlayback(history)
    },
    onError: () => setFailed(true),
  }), createElement(AttachToMessage, { className: 'link-button attach-clip', file: { toolExecutionId: tool.id } }))
}
