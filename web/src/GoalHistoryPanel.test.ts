import assert from 'node:assert/strict'
import test from 'node:test'
import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { GoalHistory } from './GoalHistoryPanel.ts'

test('goal history paging controls name what they page', () => {
  const html = renderToStaticMarkup(createElement(GoalHistory, { conversationId: 'conversation', scopeId: 'scope' }))
  assert.match(html, /<summary>Browse all goals<\/summary>/)
  for (const label of ['Previous goals', 'Next goals', 'Reload goals'])
    assert.match(html, new RegExp(`<button type="button"[^>]*>${label}</button>`))
})
