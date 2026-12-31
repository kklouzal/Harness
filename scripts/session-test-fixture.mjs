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
  contextSettings: { revision: 7 },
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

/**
 * Runs in the page (page.addInitScript). The App reads one window of a conversation's history from `…/history`, which the
 * server composes of the window's start and four lists. A script's fixture serves those five, and this answers `…/history`
 * from them as the server does (FeatureEndpoints.HistoryAsync), so each fixture keeps one source for its rows.
 */
export function installHistoryReads() {
  const nativeFetch = window.fetch
  window.fetch = async function (input, init = {}) {
    const url = new URL(typeof input === 'string' ? input : input.url ?? input, location.href)
    const conversation = /^(\/api\/conversations\/[^/]+)\/history$/.exec(url.pathname)?.[1]
    if (!conversation) return nativeFetch.call(this, input, init)
    const read = (list, query) => nativeFetch.call(this, `${conversation}/${list}${query.size > 0 ? `?${query}` : ''}`, init)
    const query = url.searchParams
    if (query.has('limit')) {
      const start = await read('history-window', query)
      if (!start.ok) return start
      const { fromRunId, fromRunSequence } = await start.json()
      query.delete('limit')
      if (fromRunId) query.set('fromRunId', fromRunId)
      if (fromRunSequence != null) query.set('fromRunSequence', fromRunSequence)
    }
    const lists = await Promise.all([['messages'], ['reasoning-messages', 'includeContent'], ['runs'], ['tool-executions', 'includeOutput']]
      .map(([list, flag]) => read(list, new URLSearchParams([...(flag ? [[flag, 'false']] : []), ...query]))))
    const refusal = lists.find((response) => !response.ok)
    if (refusal) return refusal
    const [messages, reasoningMessages, runs, toolExecutions] = await Promise.all(lists.map((response) => response.json()))
    const sequence = query.get('fromRunSequence')
    return Response.json({ fromRunId: query.get('fromRunId'), fromRunSequence: sequence === null ? null : Number(sequence),
      messages, reasoningMessages, runs, toolExecutions })
  }
}

/** Register after a script's catch-all route: Playwright consults the newest match first. */
export async function installSessionRoutes(page, { auth = authState, bootstrap = clientBootstrap } = {}) {
  await page.addInitScript(installHistoryReads)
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
