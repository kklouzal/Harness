import assert from 'node:assert/strict'
import { ApiError, type api } from './appApi.ts'
import type { ExecJobStatus } from './appTypes.ts'
import test from 'node:test'
import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { loadViewedMedia, parseViewedMedia, ToolMediaPreview, ViewedMediaContent } from './toolMediaPreview.ts'
import { GeneratedToolAudio } from './generatedToolImage.ts'

const tool = { id: 'view-id', providerToolName: 'media_view', status: 'succeeded' as const, completedAt: null }

test('collapsed, failed, running and unrelated tools do not mount a preview', () => {
  for (const props of [
    { tool, expanded: false },
    { tool: { ...tool, status: 'failed' as const }, expanded: true },
    { tool: { ...tool, status: 'running' as const }, expanded: true },
    { tool: { ...tool, providerToolName: 'exec' }, expanded: true },
  ]) assert.equal(renderToStaticMarkup(createElement(ToolMediaPreview, props)), '')
})

test('a picture made in the background has a preview once its job succeeded', () => {
  const render = (status: ExecJobStatus) => renderToStaticMarkup(createElement(ToolMediaPreview, { expanded: true,
    tool: { ...tool, providerToolName: 'image_generate', background: { status, exitCode: null, completedAt: null } } }))
  for (const status of ['running', 'failed', 'cancelled'] as const) assert.equal(render(status), '', status)
  assert.match(render('succeeded'), /\/api\/tool-executions\/view-id\/image/)
})

test('expanded media views and Cloak captures mount lazy metadata while generation keeps its existing preview', () => {
  for (const providerToolName of ['media_view', 'cloak_capture', 'desktop_view', 'desktop_act', 'desktop_record']) {
    const html = renderToStaticMarkup(createElement(ToolMediaPreview, { tool: { ...tool, providerToolName }, expanded: true }))
    assert.match(html, /Loading viewed media/)
    assert.doesNotMatch(html, /<img|<video|src=/)
  }
  const generated = renderToStaticMarkup(createElement(ToolMediaPreview, { tool: { ...tool, providerToolName: 'image_generate' }, expanded: true }))
  assert.match(generated, /\/api\/tool-executions\/view-id\/image/)
  // A generated clip is not a bubble preview: it plays inline at its call (GeneratedToolAudio, below).
  assert.equal(renderToStaticMarkup(createElement(ToolMediaPreview, { tool: { ...tool, providerToolName: 'generate_audio' }, expanded: true })), '')
})

test('an MCP tool shows the picture its model was given, and nothing for other results', () => {
  const render = (receipt?: string) => renderToStaticMarkup(createElement(ToolMediaPreview,
    { tool: { ...tool, providerToolName: 'computer-use__screenshot' }, expanded: true, receipt }))
  assert.match(render('{"status":"succeeded","content":[{"type":"image","delivered_to_model":true}]}'), /Loading viewed media/)
  assert.equal(render('{"status":"succeeded","content":[{"type":"image","note":"Saved, not shown live"}]}'), '')
  // Text of the MCP server cannot stand in for the mark: inside the receipt its quotes are escaped.
  assert.equal(render(JSON.stringify({ content: [{ type: 'text', text: '"delivered_to_model":true' }] })), '')
  assert.equal(render(), '')
})

test('a generated clip renders inline at its call, collapsed or not, and never with an autoplay attribute', () => {
  const audio = renderToStaticMarkup(createElement(GeneratedToolAudio, { tool: { ...tool, providerToolName: 'generate_audio' } }))
  assert.match(audio, /<audio/)
  assert.match(audio, /src="\/api\/tool-executions\/view-id\/audio"/)
  assert.match(audio, /preload="metadata"/)
  assert.doesNotMatch(audio, /autoplay/i)
  for (const status of ['running', 'failed'] as const)
    assert.equal(renderToStaticMarkup(createElement(GeneratedToolAudio, { tool: { ...tool, providerToolName: 'generate_audio', status } })), '')
  assert.equal(renderToStaticMarkup(createElement(GeneratedToolAudio, { tool })), '')
})

test('image, video and audio previews use only the exact local snapshot with a download fallback', () => {
  const image = renderToStaticMarkup(createElement(ViewedMediaContent, { id: 'view/id', media: { kind: 'image', mediaType: 'image/png', byteLength: 10 } }))
  assert.match(image, /src="\/api\/tool-executions\/view%2Fid\/media\/content"/)
  assert.match(image, /loading="lazy"/)
  assert.match(image, /alt="Viewed image"/)
  const video = renderToStaticMarkup(createElement(ViewedMediaContent, { id: 'video-id', media: { kind: 'video', mediaType: 'video/mp4', byteLength: 10 } }))
  assert.match(video, /<video/)
  assert.doesNotMatch(video, /controls/)
  assert.match(video, /playsInline=""/)
  assert.match(video, /preload="metadata"/)
  assert.doesNotMatch(video, /autoplay/i)
  assert.match(video, /\/media\/content\?download=true/)
  const audio = renderToStaticMarkup(createElement(ViewedMediaContent, { id: 'audio-id', media: { kind: 'audio', mediaType: 'audio/wav', byteLength: 100 } }))
  assert.match(audio, /<audio/)
  assert.match(audio, /controls=""/)
  assert.match(audio, /preload="metadata"/)
  assert.match(audio, /src="\/api\/tool-executions\/audio-id\/media\/content"/)
  assert.doesNotMatch(audio, /autoplay/i)
})

test('metadata rejects mismatched types, executable formats and invalid sizes', () => {
  for (const metadata of [null, {},
    { kind: 'image', mediaType: 'video/mp4', byteLength: 1 },
    { kind: 'image', mediaType: 'image/svg+xml', byteLength: 1 },
    { kind: 'audio', mediaType: 'audio/wav; executable=true', byteLength: 100 },
    { kind: 'audio', mediaType: 'video/mp4', byteLength: 100 },
    { kind: 'video', mediaType: 'video/mp4', byteLength: 0 },
    { kind: 'video', mediaType: 'video/mp4', byteLength: 25 * 1024 * 1024 + 1 },
  ]) assert.throws(() => parseViewedMedia(metadata))
  assert.equal(parseViewedMedia({ kind: 'video', mediaType: 'video/mp4', byteLength: 25 * 1024 * 1024 }).byteLength, 25 * 1024 * 1024)
  assert.equal(parseViewedMedia({ kind: 'audio', mediaType: 'audio/wav', byteLength: 100 }).kind, 'audio')
})

test('metadata fetch is scoped to tool id, uncached, cancellable and distinguishes absent snapshots', async () => {
  const controller = new AbortController()
  const request = (async (path: string, options?: RequestInit) => {
    assert.equal(path, '/api/tool-executions/view%2Fid/media')
    assert.equal(options?.signal, controller.signal)
    assert.equal(options?.cache, 'no-store')
    return { kind: 'video', mediaType: 'video/mp4', byteLength: 10 }
  }) as typeof api
  const refusing = (status: number) => (async () => { throw new ApiError('Refused', status) }) as typeof api
  assert.equal((await loadViewedMedia('view/id', controller.signal, request))?.kind, 'video')
  assert.equal(await loadViewedMedia('old', controller.signal, refusing(404)), null)
  await assert.rejects(() => loadViewedMedia('bad', controller.signal, refusing(500)))
  await assert.rejects(() => loadViewedMedia('cancelled', controller.signal, (async () => { throw new DOMException('Aborted', 'AbortError') }) as typeof api))
})
