import assert from 'node:assert/strict'
import test from 'node:test'
import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { transcriptNodes } from './transcriptView.ts'

test('renders tool bubbles inside chat history at their durable run-sequence position', () => {
  const messages = [
    { id: 'terminal', runId: 'run-a', runSequence: 2, createdAt: '2026-01-01T00:00:01Z', content: 'Done.' },
    { id: 'intro', runId: 'run-a', runSequence: 0, createdAt: '2026-01-01T00:00:03Z', content: 'Checking now.' },
  ]
  const tools = [
    { id: 'tool', runId: 'run-a', runSequence: 1, startedAt: '2026-01-01T00:00:02Z', command: 'pwd' },
  ]

  const html = renderToStaticMarkup(transcriptNodes(
    messages,
    tools,
    (message) => createElement('article', { 'data-message-id': message.id }, message.content),
    (tool) => createElement('article', { className: 'tool-bubble', 'data-tool-id': tool.id }, tool.command),
  ))

  assert.match(html, /^<div class="chat-history" data-transcript-history="true" role="log">/)
  assert.ok(html.indexOf('data-message-id="intro"') < html.indexOf('data-tool-id="tool"'))
  assert.ok(html.indexOf('data-tool-id="tool"') < html.indexOf('data-message-id="terminal"'))
  assert.doesNotMatch(html, /tool-activity|Tool activity/i)
})
