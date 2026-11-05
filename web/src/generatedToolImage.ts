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
