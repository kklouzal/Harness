import { createElement, useEffect, useState, type MouseEvent } from 'react'
import { ApiError, api } from './appApi.ts'
import type { ToolExecution } from './appTypes.ts'
import { AttachToMessage, useAttachableDrag } from './attachableFile.ts'
import { GeneratedToolImage, generatedMediaTools } from './generatedToolImage.ts'
import { MediaThumbnail } from './mediaThumbnail.ts'
import { sessionResourceUrl } from './sessionTransport.ts'

type PreviewTool = Pick<ToolExecution, 'id' | 'providerToolName' | 'status' | 'background'>
type ViewedMedia = { kind: 'image' | 'video' | 'audio'; mediaType: string; byteLength: number }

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

// Harness's own tools that show their model something. `desktop_act` has a preview when it was asked for a frame after
// its actions, and otherwise says none is available.
const viewedMediaTools = new Set(['media_view', 'cloak_capture', 'desktop_view', 'desktop_act', 'desktop_record'])

/** Whether an MCP server's tool (`server__tool`) gave the model a picture or a sound: its receipt marks that item. */
const mcpShowedMedia = (toolName: string, receipt: string | undefined) =>
  toolName.includes('__') && receipt !== undefined && /"delivered_to_model":\s*true/.test(receipt)

export function ToolMediaPreview({ tool, expanded, receipt }: { tool: PreviewTool; expanded: boolean; receipt?: string | undefined }) {
  if (!expanded || tool.status !== 'succeeded') return null
  // A call in the background has succeeded as a call; its picture or video is there when its job has.
  if (tool.background && tool.background.status !== 'succeeded') return null
  if (generatedMediaTools.has(tool.providerToolName)) return createElement(GeneratedToolImage, { key: tool.id, tool, expanded })
  if (!tool.providerToolName || !viewedMediaTools.has(tool.providerToolName) && !mcpShowedMedia(tool.providerToolName, receipt)) return null
  return createElement(ViewedMediaPreview, { key: tool.id, id: tool.id })
}

function ViewedMediaPreview({ id }: { id: string }) {
  const [media, setMedia] = useState<ViewedMedia | 'loading' | 'failed' | null>('loading')
  const [attempt, setAttempt] = useState(0)
  useEffect(() => {
    const controller = new AbortController()
    let active = true
    const timeout = setTimeout(() => controller.abort(), 15_000)
    void loadViewedMedia(id, controller.signal).then((result) => {
      if (active) setMedia(controller.signal.aborted ? 'failed' : result)
    }).catch(() => {
      if (active) setMedia('failed')
    }).finally(() => clearTimeout(timeout))
    return () => { active = false; clearTimeout(timeout); controller.abort() }
  }, [id, attempt])
  const retry = (event: MouseEvent<HTMLButtonElement>) => {
    event.currentTarget.parentElement?.focus({ preventScroll: true })
    setMedia('loading')
    setAttempt(value => value + 1)
  }
  return createElement('div', { tabIndex: -1 },
    media && typeof media === 'object'
      ? createElement(ViewedMediaContent, { id, media })
      : createElement('p', { className: 'tool-phase-note', role: 'status' }, media === 'loading'
          ? 'Loading viewed media…' : media === 'failed' ? 'Media preview could not be loaded.' : 'No saved preview is available for this call.'),
    media === 'failed' && createElement('button', { type: 'button', className: 'secondary-button', onClick: retry }, 'Retry preview'))
}

export function ViewedMediaContent({ id, media }: { id: string; media: ViewedMedia }) {
  const [failed, setFailed] = useState(false)
  const path = `/api/tool-executions/${encodeURIComponent(id)}/media/content`
  const source = sessionResourceUrl(path), download = sessionResourceUrl(`${path}?download=true`)
  const file = { toolExecutionId: id }
  const drag = useAttachableDrag(file)
  const content = failed
    ? createElement('p', { className: 'tool-phase-note' }, 'Your browser could not display this media. You can download the saved file.')
    : media.kind === 'audio'
      ? createElement('audio', { className: 'attachment-audio', 'aria-label': 'Captured audio', controls: true,
        preload: 'metadata', src: source, onError: () => setFailed(true) })
      : createElement(MediaThumbnail, { media: { kind: media.kind, name: media.kind === 'image' ? 'Viewed image' : 'Viewed video', source, download, file },
        onError: () => setFailed(true) })
  return createElement('div', { tabIndex: -1 }, content,
    failed && createElement('button', { className: 'secondary-button', type: 'button', onClick: (event: MouseEvent<HTMLButtonElement>) => {
      event.currentTarget.parentElement?.focus({ preventScroll: true })
      setFailed(false)
    } }, 'Retry preview'),
    createElement('p', { className: 'viewed-media-actions' },
      createElement(AttachToMessage, { className: 'link-button', file }),
      createElement('a', { href: download, download: true, ...drag }, 'Download viewed media')))
}
