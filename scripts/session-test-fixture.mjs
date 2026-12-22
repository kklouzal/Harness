// What every production-App browser fixture needs now that the App authenticates first: a signed-in
// Administrator session (GET /api/auth/state and /api/client/bootstrap), and a bridge from the App's
// fetch-based event streams to each script's in-page fake event source.

export const fixtureInstanceId = '99999999-0000-4000-8000-000000000000'
export const fixtureUserId = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
export const fixtureSessionContext = 'cccccccc-0000-4000-8000-000000000000'

/** A key in browser storage for the fixture's account (accountStorage.ts). */
export const fixtureStorageKey = (name) => `harness:${fixtureInstanceId}:${fixtureUserId}:${name}`

export const authState = (overrides = {}) => ({
  authenticated: true,
  user: { id: fixtureUserId, username: 'fixture', displayName: 'Fixture user', role: 'Administrator' },
  sessionContext: fixtureSessionContext,
  antiforgeryToken: 'fixture-antiforgery',
  emailRecovery: false,
  ...overrides,
})

export const clientBootstrap = (overrides = {}) => ({
  instanceId: fixtureInstanceId,
  contextSettings: { revision: 7, goalLedgerMode: 'disabled' },
  languagePacks: [],
  https: null,
  devices: { registered: 0, onTransitionRoot: 0 },
  ...overrides,
})

/**
 * The URL pattern for a script's catch-all route: the App's API (`origin`/api/...) and every request to another origin,
 * which the script refuses. The App's other same-origin requests load without a round trip to the script: Playwright
 * matches a RegExp before it hands a request over, unlike a function or a glob for every URL. Under the Vite dev server
 * a page load is hundreds of module requests, so the dev-server smokes use it.
 */
export const fixtureRoutes = (origin) => new RegExp(`^(?!${origin.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}/(?!api/))`)

/** Register after a script's catch-all route: Playwright consults the newest match first. */
export async function installSessionRoutes(page, { auth = authState, bootstrap = clientBootstrap } = {}) {
  await page.route('**/api/auth/state', (route) => route.fulfill({ json: auth() }))
  await page.route('**/api/client/bootstrap', (route) => route.fulfill({ json: bootstrap() }))
  // Not offered here, so scripts keep one document per navigation; account-session-ui covers the real entry.
  await page.route('**/api/client/upgrade', (route) => route.fulfill({ status: 404, json: {} }))
  await page.route('**/api/auth/activity', (route) => route.fulfill({ status: 204 }))
  // Chat asks which conversations a channel binding writes to (channelConversations.ts); none here.
  await page.route('**/api/channel-bindings/conversations', (route) => route.fulfill({ json: { conversations: [] } }))
  // An Administrator's shell polls the count of feedback awaiting review for its badges (FeedbackDialog.tsx); none here.
  await page.route('**/api/admin/feedback/summary', (route) => route.fulfill({ json: { awaitingReview: 0, inDiscussion: 0, ready: 0, declined: 0,
    topics: 0, failedJobs: 0, pendingJobs: 0, curation: { configured: false, paused: false, reason: 'Curation not configured.', provider: null } } }))
}

/**
 * Runs in the page (page.addInitScript). A request for an event stream becomes one instance of the script's fake
 * `window.EventSource`: its dispatched messages are encoded onto the response body, its `onerror` fails the
 * connection, and aborting the request closes it. Scripts drive those fakes as they drove a real source.
 */
export function installFetchEventStreams() {
  const nativeFetch = window.fetch.bind(window)
  const encoder = new TextEncoder()
  window.fetch = (input, init = {}) => {
    if (new Headers(init.headers).get('Accept') !== 'text/event-stream') return nativeFetch(input, init)
    const source = new window.EventSource(typeof input === 'string' ? input : input.url)
    let control
    let ended = false
    const body = new ReadableStream({ start(controller) { control = controller } })
    const close = source.close.bind(source)
    const end = (failure) => {
      if (ended) return
      ended = true
      clearInterval(heartbeat)
      close()
      control.error(failure)
    }
    // As the server does on every quiet stream; the page replaces a connection that stays silent.
    const heartbeat = setInterval(() => control.enqueue(encoder.encode(': heartbeat\n\n')), 15_000)
    source.dispatchEvent = (event) => {
      if (!ended && event instanceof MessageEvent) control.enqueue(encoder.encode(`event: ${event.type}\n${String(event.data).split('\n').map((line) => `data: ${line}`).join('\n')}\n\n`))
      return true
    }
    source.onerror = () => end(new TypeError('Fixture connection failed'))
    const closeOnAbort = () => end(new DOMException('Aborted', 'AbortError'))
    if (init.signal?.aborted) closeOnAbort()
    else init.signal?.addEventListener('abort', closeOnAbort, { once: true })
    // A smoke that must see the state before a stream opens (a reconnect's "Reconnecting…") sets
    // window.__holdEventStreams to a promise; streams requested meanwhile open once it settles.
    const response = () => new Response(body, { headers: { 'Content-Type': 'text/event-stream' } })
    return window.__holdEventStreams ? window.__holdEventStreams.then(response) : Promise.resolve(response())
  }
}
