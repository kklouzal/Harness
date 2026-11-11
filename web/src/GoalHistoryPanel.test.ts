import assert from 'node:assert/strict'
import test from 'node:test'
import { createElement } from 'react'
import { renderToStaticMarkup } from 'react-dom/server'
import { GoalHistory, goalHistoryFailure } from './GoalHistoryPanel.ts'

test('a closed goal history offers the state filter and reload, and no pager before a page needs one', () => {
  const html = renderToStaticMarkup(createElement(GoalHistory, { conversationId: 'conversation', scopeId: 'scope' }))
  assert.match(html, /<summary>Browse all goals<\/summary>/)
  assert.match(html, /<label>Show <select><option value="all" selected="">All goals<\/option><option value="active">Active<\/option><option value="paused">Paused<\/option><option value="satisfied">Satisfied<\/option><option value="cancelled">Cancelled<\/option><\/select><\/label>/)
  assert.match(html, /<button type="button">Reload goals<\/button>/)
  for (const label of ['Previous goals', 'Next goals']) assert.doesNotMatch(html, new RegExp(label))
})

test('a failed read of the goal list names the cause and says a list still shown is the earlier one', () => {
  assert.equal(goalHistoryFailure('Database unavailable.', false), 'The goals could not be read: Database unavailable. Reload goals tries again.')
  // After a failed reload or filter change the earlier page stays on screen under the new filter value.
  assert.equal(goalHistoryFailure('Database unavailable.', true),
    'The goals could not be read again: Database unavailable. The list below is the one read before and may not match the filter; Reload goals tries again.')
})
