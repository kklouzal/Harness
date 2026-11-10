import assert from 'node:assert/strict'
import test from 'node:test'
import {
  arrangeTopics, decodeAnalysis, decodeReview, decodeTopics, isWebLink, sourceLabel, topicAreas, type FeedbackTopic,
} from './feedbackCuration.ts'
import { decodeFeedbackAdminSummary } from './feedback.ts'

const a = '11111111-1111-4111-8111-111111111111', b = '22222222-2222-4222-8222-222222222222', c = '33333333-3333-4333-8333-333333333333'
const stamp = '2026-11-09T12:00:00Z'

const analysis = {
  summary: 'Hidden button', verdict: 'actionable', verdictReason: 'Clear', severity: 'medium', size: 'S', areas: ['Chat'], analysis: 'CSS',
  sources: [{ path: 'web/src/Composer.tsx', startLine: 3, endLine: 9, note: 'Row' }], links: [{ url: 'https://example.com', title: 'Docs' }],
  related: [{ feedbackId: b, reason: 'Same' }], relatedTopics: [{ topicId: c, reason: 'Layout' }],
}

const topic = (id: string, priority: number, reports: number, last: string, extra: Record<string, unknown> = {}) => ({
  id, status: 'open', version: 1, revision: 1, priority, reports, firstReport: stamp, lastReport: last, stale: false, createdAt: stamp, updatedAt: stamp,
  content: { title: `T${id[0]}`, description: 'D', category: 'bug', areas: ['Chat'], severity: 'medium', impact: 'high', size: 'S',
    findings: [{ text: 'F', feedbackIds: [a], sources: [], links: [] }] },
  members: [{ feedbackId: a, category: 'bug', excerpt: 'E', direction: 'Do it', contribution: 'Adds', submitter: 'Alice', screenshotCount: 0, createdAt: stamp, joinedAt: stamp }],
  ...extra,
})

test('the summary says whether curation can run and where its provider is', () => {
  const summary = decodeFeedbackAdminSummary({ awaitingReview: 2, inDiscussion: 1, ready: 0, declined: 0, topics: 1, failedJobs: 0, pendingJobs: 1,
    curation: { configured: true, paused: false, reason: null, provider: { id: a, name: 'GB10', model: 'gemma', leavesNetwork: false } } })
  assert.equal(summary.awaitingReview, 2)
  assert.equal(summary.curation.provider?.leavesNetwork, false)
  const unset = decodeFeedbackAdminSummary({ awaitingReview: 0, inDiscussion: 0, ready: 0, declined: 0, topics: 0, failedJobs: 0, pendingJobs: 0,
    curation: { configured: false, paused: false, reason: 'Curation not configured.', provider: null } })
  assert.equal(unset.curation.configured, false)
  assert.throws(() => decodeFeedbackAdminSummary({ awaitingReview: -1 }))
})

test('analyses and threads decode strictly, and only http(s) links are links', () => {
  assert.equal(decodeAnalysis(analysis).sources[0]!.path, 'web/src/Composer.tsx')
  assert.throws(() => decodeAnalysis({ ...analysis, related: [{ feedbackId: 'x', reason: 'r' }] }))
  assert.throws(() => decodeAnalysis({ ...analysis, verdict: 7 }))
  const review = decodeReview({
    messages: [
      { id: a, sequence: 1, kind: 'triage', author: null, body: 'Hi', analysis, provider: 'P', model: 'M', steps: 3, promptTokens: 1, completionTokens: 1, createdAt: stamp },
      { id: b, sequence: 2, kind: 'reopened', author: { id: c, displayName: null }, body: null, analysis: null, provider: null, model: null, steps: null,
        promptTokens: null, completionTokens: null, createdAt: stamp },
    ],
    jobs: [{ id: c, kind: 'reply', state: 'failed', attempts: 4, availableAt: stamp, lastError: 'No submit' }],
    topic: null, direction: null, declineReason: null, readySequence: null, revision: 4,
  })
  assert.equal(review.messages[0]!.analysis?.verdict, 'actionable')
  assert.equal(review.jobs[0]!.state, 'failed')
  assert.throws(() => decodeReview({ ...review, messages: [{ ...review.messages[0], kind: 'system' }] }))
  assert.equal(isWebLink('https://example.com/x'), true)
  assert.equal(isWebLink('http://192.168.1.50/'), true)
  for (const unsafe of ['javascript:alert(1)', 'data:text/html,x', 'file:///etc/passwd', 'not a url']) assert.equal(isWebLink(unsafe), false, unsafe)
  assert.equal(sourceLabel({ path: 'a.ts', startLine: 3, endLine: 9, note: '' }), 'a.ts:3-9')
  assert.equal(sourceLabel({ path: 'a.ts', startLine: 0, endLine: 0, note: '' }), 'a.ts')
})

test('the overview sorts by priority, reports or latest report and filters by category, area and decision', () => {
  const topics: FeedbackTopic[] = decodeTopics({ topics: [
    topic(a, 50, 1, '2026-11-01T00:00:00Z'),
    topic(b, 85, 2, '2026-11-02T00:00:00Z', { status: 'planned' }),
    topic(c, 40, 5, '2026-11-08T00:00:00Z', { content: { ...topic(c, 0, 0, stamp).content, category: 'enhancement', areas: ['Settings', 'chat'] } }),
  ] })
  const order = (sort: 'priority' | 'reports' | 'recent', filter = { category: null, area: null, status: null }) =>
    arrangeTopics(topics, sort, filter).map((item) => item.id)
  assert.deepEqual(order('priority'), [b, a, c])
  assert.deepEqual(order('reports'), [c, b, a])
  assert.deepEqual(order('recent'), [c, b, a])
  assert.deepEqual(order('priority', { category: 'enhancement', area: null, status: null } as never), [c])
  assert.deepEqual(order('priority', { category: null, area: 'CHAT', status: null } as never), [b, a, c])
  assert.deepEqual(order('priority', { category: null, area: 'Settings', status: null } as never), [c])
  assert.deepEqual(order('priority', { category: null, area: null, status: 'planned' } as never), [b])
  assert.deepEqual(topicAreas(topics), ['Chat', 'Settings'])
  assert.throws(() => decodeTopics({ topics: [topic(a, 1, 1, stamp, { status: 'duplicate' })] }))
  assert.throws(() => decodeTopics({ topics: [topic(a, 1, 1, stamp, { members: [{ feedbackId: 'x' }] })] }))
})
