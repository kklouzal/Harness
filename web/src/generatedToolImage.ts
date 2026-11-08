import { createElement, useState } from 'react'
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

/** The clip a generate_audio call stored, played in its tool bubble (the reply carries it as an attachment too). */
export function GeneratedToolAudio({ tool, expanded }: {
  tool: Pick<ToolExecution, 'id' | 'providerToolName' | 'status'>
  expanded: boolean
}) {
  const [failed, setFailed] = useState(false)
  if (!expanded || tool.providerToolName !== 'generate_audio' || tool.status !== 'succeeded') return null
  if (failed) return createElement('p', { className: 'tool-phase-note' }, 'Generated audio preview is unavailable.')
  return createElement('audio', {
    className: 'attachment-audio', 'aria-label': 'Generated audio', controls: true, preload: 'metadata',
    src: sessionResourceUrl(`/api/tool-executions/${encodeURIComponent(tool.id)}/audio`),
    onError: () => setFailed(true),
  })
}
