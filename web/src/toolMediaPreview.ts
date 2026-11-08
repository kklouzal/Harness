import { createElement, useEffect, useState } from 'react'
import { ApiError, api } from './appApi.ts'
import type { ToolExecution } from './appTypes.ts'
import { GeneratedToolAudio, GeneratedToolImage } from './generatedToolImage.ts'
import { sessionResourceUrl } from './sessionTransport.ts'

type PreviewTool = Pick<ToolExecution, 'id' | 'providerToolName' | 'status'>
export type ViewedMedia = { kind: 'image' | 'video' | 'audio'; mediaType: string; byteLength: number }

export function parseViewedMedia(value: unknown): ViewedMedia {
  if (!value || typeof value !== 'object') throw new Error('Invalid media preview metadata.')
  const media = value as Record<string, unknown>
  const images = ['image/png', 'image/jpeg', 'image/webp']
  const videos = ['video/mp4', 'video/x-matroska']
  const audio = ['audio/wav']
  if (typeof media.mediaType !== 'string'
    || !(media.kind === 'image' ? images : media.kind === 'video' ? videos : media.kind === 'audio' ? audio : []).includes(media.mediaType)
    || typeof media.byteLength !== 'number' || !Number.isSafeInteger(media.byteLength)
    || media.byteLength < 1 || media.byteLength > 25 * 1024 * 1024) throw new Error('Invalid media preview metadata.')
  return { kind: media.kind as ViewedMedia['kind'], mediaType: media.mediaType, byteLength: media.byteLength }
}

export async function loadViewedMedia(id: string, signal: AbortSignal, request: typeof api = api): Promise<ViewedMedia | null> {
  let value: unknown
  try {
    value = await request<unknown>(`/api/tool-executions/${encodeURIComponent(id)}/media`, { signal, cache: 'no-store' })
  } catch (failure) {
    if (failure instanceof ApiError && failure.status === 404) return null
    throw new Error('Media preview could not be loaded.', { cause: failure })
  }
  return parseViewedMedia(value)
}

// The same list as the server's preview routes (`ToolMediaPreviews.OwnedPreview`). `desktop_act` has a
// preview when it was asked for a frame after its actions, and otherwise says none is available.
const viewedMediaTools = new Set(['media_view', 'cloak_capture', 'desktop_view', 'desktop_act', 'desktop_record'])

export function ToolMediaPreview({ tool, expanded }: { tool: PreviewTool; expanded: boolean }) {
  if (!expanded || tool.status !== 'succeeded') return null
  if (tool.providerToolName === 'image_generate') return createElement(GeneratedToolImage, { tool, expanded })
  if (tool.providerToolName === 'generate_audio') return createElement(GeneratedToolAudio, { tool, expanded })
  if (!tool.providerToolName || !viewedMediaTools.has(tool.providerToolName)) return null
  return createElement(ViewedMediaPreview, { key: tool.id, id: tool.id })
}

function ViewedMediaPreview({ id }: { id: string }) {
  const [media, setMedia] = useState<ViewedMedia | null>(null)
  const [note, setNote] = useState('Loading viewed media…')
  useEffect(() => {
    const controller = new AbortController()
    let active = true
    const timeout = setTimeout(() => controller.abort(), 15_000)
    void loadViewedMedia(id, controller.signal).then((result) => {
      if (!active) return
      setMedia(result)
      setNote(result ? '' : 'No saved preview is available for this call.')
    }).catch(() => {
      if (active) setNote('Media preview could not be loaded. Reopen the bubble to retry.')
    }).finally(() => clearTimeout(timeout))
    return () => { active = false; clearTimeout(timeout); controller.abort() }
  }, [id])
  return media ? createElement(ViewedMediaContent, { id, media })
    : createElement('p', { className: 'tool-phase-note', role: 'status' }, note)
}

export function ViewedMediaContent({ id, media }: { id: string; media: ViewedMedia }) {
  const [failed, setFailed] = useState(false)
  const path = `/api/tool-executions/${encodeURIComponent(id)}/media/content`
  const source = sessionResourceUrl(path)
  const content = failed
    ? createElement('p', { className: 'tool-phase-note' }, 'Your browser could not display this media. You can download the saved file.')
    : media.kind === 'image'
      ? createElement('img', { className: 'attachment-image', alt: 'Viewed image', loading: 'lazy', src: source, onError: () => setFailed(true) })
      : media.kind === 'audio'
        ? createElement('audio', { className: 'attachment-audio', 'aria-label': 'Captured audio', controls: true,
          preload: 'metadata', src: source, onError: () => setFailed(true) })
        : createElement('video', { className: 'attachment-video', 'aria-label': 'Viewed video', controls: true, playsInline: true,
          preload: 'metadata', src: source, onError: () => setFailed(true) })
  return createElement('div', null, content,
    createElement('a', { href: sessionResourceUrl(`${path}?download=true`), download: true }, 'Download viewed media'))
}
