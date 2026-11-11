import assert from 'node:assert/strict'
import test from 'node:test'
import { formatDateTime } from './dateTime.ts'
import {
  admitScreenshots, decodeFeedbackDetail, decodeFeedbackPage, emptyFeedbackDraft, feedbackContext, feedbackDraftHasContent, feedbackForm,
  feedbackPaths, MAX_SCREENSHOT_BYTES, MAX_SCREENSHOTS, PNG_HEADER_BYTES, pngHeaderProblem, validateFeedbackDraft, type FeedbackDraft,
  type ScreenshotCandidate,
} from './feedback.ts'

/** The first bytes of a PNG claiming the given size. */
function header(width = 800, height = 600, signature = [137, 80, 78, 71, 13, 10, 26, 10], type = 'IHDR'): Uint8Array {
  const bytes = new Uint8Array(PNG_HEADER_BYTES)
  bytes.set(signature)
  const view = new DataView(bytes.buffer)
  view.setUint32(8, 13)
  bytes.set([...type].map((letter) => letter.charCodeAt(0)), 12)
  view.setUint32(16, width)
  view.setUint32(20, height)
  return bytes
}
const blob = (size: number) => new Blob([new Uint8Array(size)], { type: 'image/png' })
const candidate = (name: string, size: number, bytes = header()): ScreenshotCandidate => ({ id: name, blob: blob(size), name, source: 'file', header: bytes })

test('a PNG header is checked for signature, IHDR, size and dimensions', () => {
  assert.equal(pngHeaderProblem('a.png', 10, header()), null)
  assert.match(pngHeaderProblem('a.jpg', 10, header(800, 600, [0xff, 0xd8, 0xff, 0xe0, 0, 0, 0, 0]))!, /a\.jpg is not a PNG image/)
  assert.match(pngHeaderProblem('a.png', 10, header(800, 600, undefined, 'IDAT'))!, /not a valid PNG/)
  assert.match(pngHeaderProblem('a.png', 10, header().subarray(0, 16))!, /not a valid PNG/)
  assert.match(pngHeaderProblem('big.png', MAX_SCREENSHOT_BYTES + 1, header())!, /big\.png is 1\.0 MB; each screenshot may be at most 1 MB/)
  assert.equal(pngHeaderProblem('edge.png', MAX_SCREENSHOT_BYTES, header()), null)
  assert.match(pngHeaderProblem('wide.png', 10, header(16_385, 1))!, /16385×1 pixels/)
  assert.match(pngHeaderProblem('huge.png', 10, header(16_384, 16_384))!, /64 megapixels/)
  assert.match(pngHeaderProblem('empty.png', 0, header())!, /empty/)
})

test('screenshots are admitted in order within the count and total limits', () => {
  const full = Array.from({ length: 15 }, (_, index) => candidate(`s${index}.png`, MAX_SCREENSHOT_BYTES))
  const first = admitScreenshots([], full)
  assert.equal(first.screenshots.length, 15)
  assert.deepEqual(first.refusals, [])
  assert.deepEqual(first.screenshots[0]!.width, 800)
  // The sixteenth fits exactly; the seventeenth is over the count.
  const second = admitScreenshots(first.screenshots, [candidate('fits.png', MAX_SCREENSHOT_BYTES), candidate('over.png', 10)])
  assert.equal(second.screenshots.length, MAX_SCREENSHOTS)
  assert.deepEqual(second.refusals, [`over.png was not added: at most ${MAX_SCREENSHOTS} screenshots.`])
  // A refused candidate does not stop the ones after it.
  const mixed = admitScreenshots([], [candidate('note.txt', 10, new TextEncoder().encode('hello world, not a png!!')), candidate('ok.png', 10)])
  assert.deepEqual(mixed.screenshots.map((shot) => shot.name), ['ok.png'])
  assert.match(mixed.refusals[0]!, /note\.txt is not a PNG image/)
})

test('the total limit refuses a candidate that would pass 16 MB', () => {
  const almost = admitScreenshots([], Array.from({ length: 15 }, (_, index) => candidate(`s${index}.png`, MAX_SCREENSHOT_BYTES)))
  const draft = { ...emptyFeedbackDraft(), category: 'bug' as const, body: 'x', screenshots: [...almost.screenshots,
    { id: 'x', blob: blob(MAX_SCREENSHOT_BYTES + 1), name: 'x', source: 'file' as const, width: 1, height: 1 }] }
  assert.deepEqual(validateFeedbackDraft(draft), { screenshots: 'Screenshots may total at most 16 MB.' })
})

test('a draft is validated as the server will, by field', () => {
  assert.deepEqual(validateFeedbackDraft(emptyFeedbackDraft()), { category: 'Choose a category.', body: 'Describe your feedback.' })
  const draft: FeedbackDraft = { ...emptyFeedbackDraft(), category: 'enhancement', body: '  Dark mode  ' }
  assert.deepEqual(validateFeedbackDraft(draft), {})
  assert.match(validateFeedbackDraft({ ...draft, body: 'x'.repeat(20_001) }).body!, /at most 20,000 characters \(now 20,001\)/)
  assert.deepEqual(validateFeedbackDraft({ ...draft, body: ' \n\t ' }), { body: 'Describe your feedback.' })
  assert.deepEqual(validateFeedbackDraft({ ...draft, category: 'question' as never }), { category: 'Choose a category.' })
})

test('only content makes a draft worth keeping or confirming to discard', () => {
  assert.equal(feedbackDraftHasContent(emptyFeedbackDraft()), false)
  assert.equal(feedbackDraftHasContent({ ...emptyFeedbackDraft(), includeContext: false }), false)
  assert.equal(feedbackDraftHasContent({ ...emptyFeedbackDraft(), body: '   ' }), false)
  assert.equal(feedbackDraftHasContent({ ...emptyFeedbackDraft(), body: 'a' }), true)
  assert.equal(feedbackDraftHasContent({ ...emptyFeedbackDraft(), category: 'other' }), true)
  const shot = admitScreenshots([], [candidate('a.png', 5)]).screenshots
  assert.equal(feedbackDraftHasContent({ ...emptyFeedbackDraft(), screenshots: shot }), true)
  assert.notEqual(emptyFeedbackDraft(), emptyFeedbackDraft())
})

test('the context holds exactly the fields the server accepts, bounded', () => {
  const context = feedbackContext({ location: { hash: '#/settings' }, navigator: { userAgent: 'Agent\u0007' + 'x'.repeat(600) },
    innerWidth: 1400.4, innerHeight: 900, devicePixelRatio: 1.25, colorScheme: 'dark', now: new Date('2026-11-09T12:00:00Z') })
  assert.deepEqual(Object.keys(context).sort(), ['devicePixelRatio', 'route', 'theme', 'timestamp', 'userAgent', 'view', 'viewport'])
  assert.equal(context.view, 'settings')
  assert.equal(context.userAgent.length, 512)
  assert.ok(context.userAgent.startsWith('Agent '))
  assert.deepEqual(context.viewport, { width: 1400, height: 900 })
  assert.equal(context.timestamp, '2026-11-09T12:00:00.000Z')
  assert.equal(feedbackContext({ location: { hash: '' }, navigator: { userAgent: '' }, innerWidth: 1, innerHeight: 1, devicePixelRatio: 1,
    colorScheme: '', now: new Date() }).view, 'chat')
})

test('the form sends the trimmed body, the context only when kept, and every screenshot', async () => {
  const context = feedbackContext({ location: { hash: '#/chat' }, navigator: { userAgent: 'UA' }, innerWidth: 10, innerHeight: 10,
    devicePixelRatio: 1, colorScheme: 'dark', now: new Date('2026-11-09T12:00:00Z') })
  const screenshots = admitScreenshots([], [candidate('a.png', 3), candidate('b.png', 4)]).screenshots
  const draft: FeedbackDraft = { category: 'bug', body: '  It broke.  ', screenshots, includeContext: true }
  const form = feedbackForm(draft, context)
  assert.equal(form.get('category'), 'bug')
  assert.equal(form.get('body'), 'It broke.')
  assert.deepEqual(JSON.parse(form.get('context') as string), context)
  const files = form.getAll('screenshots') as File[]
  assert.deepEqual(files.map((file) => [file.name, file.size]), [['screenshot-1.png', 3], ['screenshot-2.png', 4]])
  assert.equal(feedbackForm({ ...draft, includeContext: false }, context).has('context'), false)
})

test('responses are decoded strictly', () => {
  const id = '11111111-1111-4111-8111-111111111111', shot = '22222222-2222-4222-8222-222222222222'
  // A submitter's view: their status, no Administrator fields.
  const summary = { id, category: 'bug', excerpt: 'x', status: 'received', screenshotCount: 1, createdAt: '2026-11-09T12:00:00Z',
    updatedAt: '2026-11-09T12:00:00Z', submitter: null, reviewState: null, resolution: null, revision: null, curation: null, topicId: null }
  assert.equal(decodeFeedbackPage({ items: [summary], nextBefore: null }).items[0]!.status, 'received')
  for (const status of ['new', 'triaged', 'duplicate', 'closed'])
    assert.throws(() => decodeFeedbackPage({ items: [{ ...summary, status }], nextBefore: null }), status)
  assert.throws(() => decodeFeedbackPage({ items: [{ ...summary, category: 'question' }], nextBefore: null }))
  // An Administrator's: the review state and the curator's brief.
  const admin = { ...summary, status: 'under_review', reviewState: 'in_discussion', revision: 3, topicId: shot,
    submitter: { id, displayName: 'Alice', username: 'alice' }, curation: { verdict: 'actionable', summary: 'S', jobKind: 'reply', jobState: 'pending' } }
  const decoded = decodeFeedbackPage({ items: [admin], nextBefore: null }).items[0]!
  assert.equal(decoded.reviewState, 'in_discussion')
  assert.equal(decoded.curation?.jobState, 'pending')
  assert.throws(() => decodeFeedbackPage({ items: [{ ...admin, reviewState: 'new' }], nextBefore: null }))
  assert.throws(() => decodeFeedbackPage({ items: [{ ...admin, curation: { verdict: 1 } }], nextBefore: null }))
  const detail = { summary, body: 'x', context: null, adminNote: null, stateChangedBy: null, stateChangedAt: null, own: true,
    screenshots: [{ id: shot, ordinal: 0, width: 1, height: 1, byteLength: 1, url: `/api/feedback/${id}/screenshots/${shot}` }] }
  assert.equal(decodeFeedbackDetail(detail).screenshots[0]!.url, `/api/feedback/${id}/screenshots/${shot}`)
  // A screenshot URL is only ever this feedback's own route.
  assert.throws(() => decodeFeedbackDetail({ ...detail, screenshots: [{ ...detail.screenshots[0], url: 'https://elsewhere.test/x.png' }] }))
  assert.equal(feedbackPaths.all({ category: 'bug', state: null }, id), `/api/admin/feedback?category=bug&before=${id}`)
  assert.equal(feedbackPaths.all({ category: null, state: 'awaiting_review' }, null), '/api/admin/feedback?state=awaiting_review')
  assert.equal(feedbackPaths.all({ category: null, state: null }, null), '/api/admin/feedback')
})

test('sizes read against the megabyte limits, and a small image never reads as 0.00 MB', async () => {
  const { formatMegabytes } = await import('./feedback.ts')
  assert.equal(formatMegabytes(0), '0.00 MB')
  assert.equal(formatMegabytes(180), '1 kB')
  assert.equal(formatMegabytes(4096), '4 kB')
  assert.equal(formatMegabytes(10_485), '10 kB')
  assert.equal(formatMegabytes(10_486), '0.01 MB')
  assert.equal(formatMegabytes(178_257), '0.17 MB')
  assert.equal(formatMegabytes(3 * 1_048_576), '3.0 MB')
})

test('stored diagnostic details read with the labels the dialog showed, in its order', async () => {
  const { feedbackContextRows } = await import('./feedback.ts')
  const rows = feedbackContextRows({ route: '#/settings', view: 'settings', userAgent: 'Fixture/1.0', viewport: { width: 1440, height: 900 },
    devicePixelRatio: 2, timestamp: '2026-11-08T12:00:00.000Z', theme: 'dark', harnessVersion: '8d1812414d6d', later: { a: 1 } })
  assert.deepEqual(rows.map(([term]) => term), ['Harness version', 'Page', 'Browser', 'Window', 'Time', 'Theme', 'later'])
  const value = Object.fromEntries(rows)
  assert.equal(value['Window'], '1440 × 900 at 2× pixel ratio')
  assert.equal(value['Page'], '#/settings')
  assert.equal(value['Time'], formatDateTime('2026-11-08T12:00:00.000Z'))
  assert.equal(value['later'], '{"a":1}')
  // Without the window, the pixel ratio keeps its own row instead of vanishing.
  assert.deepEqual(feedbackContextRows({ devicePixelRatio: 1.5 }), [['devicePixelRatio', '1.5']])
})
