import assert from 'node:assert/strict'
import test from 'node:test'
import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { InteractiveTerminalPanel } from './InteractiveTerminalPanel.ts'

test('the closed terminal toggle is named by its visible text, not a session identifier', () => {
  const sessionId = '3f2a9c1e-0000-4000-8000-000000000001'
  const html = renderToStaticMarkup(createElement(InteractiveTerminalPanel, {
    conversationId: 'conversation',
    session: { sessionId, agentId: 'agent', runId: 'run', command: 'bash', status: 'running', exitCode: null, outputBytes: 0,
      rows: 24, columns: 80, startedAt: '2026-10-01T00:00:00Z', completedAt: null, error: null } as never,
  }))
  assert.match(html, /<button aria-expanded="false" class="interactive-terminal-toggle" type="button">Show live terminal<\/button>/)
  assert.doesNotMatch(html, new RegExp(sessionId))
})
