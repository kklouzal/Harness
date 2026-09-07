import assert from 'node:assert/strict'
import test from 'node:test'
import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { GeneratedToolImage } from './generatedToolImage.ts'

const tool = { id: 'specific-tool-id', providerToolName: 'image_generate', status: 'succeeded' as const }

test('expanded successful generation previews that exact tool through the local endpoint', () => {
  const html = renderToStaticMarkup(createElement(GeneratedToolImage, { tool, expanded: true }))
  assert.match(html, /src="\/api\/tool-executions\/specific-tool-id\/image"/)
  assert.match(html, /loading="lazy"/)
  assert.match(html, /alt="Generated image"/)
})

test('collapsed, unsuccessful and unrelated tools do not load images', () => {
  for (const props of [
    { tool, expanded: false },
    { tool: { ...tool, status: 'failed' as const }, expanded: true },
    { tool: { ...tool, status: 'running' as const }, expanded: true },
    { tool: { ...tool, providerToolName: 'image_view' }, expanded: true },
  ]) assert.equal(renderToStaticMarkup(createElement(GeneratedToolImage, props)), '')
})
