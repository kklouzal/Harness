// Chats, projects and their conversations for scripts/test-chat-rail.mjs, over the stand-in server of latency-fixture.mjs, with the
// lists' order as the server keeps it (src/Harness.Server/ListOrder.cs, docs/api.md "List order"). Invented data only.
import { latencyFixture } from './latency-fixture.mjs'
import { attentionPage } from './attention-test-fixture.mjs'

const START = Date.UTC(2026, 9, 1)
const uuid = (kind, n) => `${kind}0000000-0000-4000-8000-${String(n).padStart(12, '0')}`
export const projectId = (n) => uuid('a', n)
export const codingId = (project, n) => uuid('b', project * 100 + n)
const time = (hours) => new Date(START + hours * 3_600_000).toISOString()
const micro = (at) => Date.parse(at) * 1_000

const chatTitles = ['Plan the garden', 'Compare two printers', 'Letter to the school', 'Bread recipe', 'Trip in autumn', 'Budget for March', 'Names for the boat', 'Which bicycle?']
const projectNames = ['Weather station', 'Recipe book', 'Bird counter', 'Chess clock', 'Photo frame', 'Map tiles', 'Tide table']

export async function chatRailFixture(dist, { think = 5, chats = chatTitles.length, projects: projectCount = projectNames.length } = {}) {
  const app = await latencyFixture(dist, { think, chats, longItems: 60 })
  app.conversations.forEach((chat, n) => {
    chat.title = chatTitles[n] ?? `Chat ${n}`
    chat.createdAt = time(n); chat.lastActivityAt = time(1_000 - n)
  })
  const state = {
    projects: projectNames.slice(0, projectCount).map((name, n) => ({ id: projectId(n), name, defaultBranch: 'main', defaultAgentId: null, defaultProviderId: null, defaultModel: null,
      storageKind: 'local', storage: null, state: 'ready', mainCommit: 'a'.repeat(40), softQuotaBytes: 10 * 1024 ** 3, language: { packs: null, formatOnEdit: null }, revision: 1,
      createdAt: time(n), updatedAt: time(n) })),
    // The first two projects have conversations.
    coding: new Map([[projectId(0), ['Read the sensor', 'Draw the wind rose', 'Store a day of values']], [projectId(1), ['Import old recipes', 'Print a page']]].map(([project, titles], index) =>
      [project, titles.map((title, n) => ({ conversationId: codingId(index, n), projectId: project, agentId: app.conversations[0].agentId, title, branchName: `harness/work-${index}${n}`,
        baseCommit: 'a'.repeat(40), forkedFromCheckpointId: null, status: 'active', worktree: { state: 'present', error: null }, mode: n === 1 ? 'plan' : 'build', modeRevision: 1, syncOperation: null,
        lastActivityAt: time(500 - n), createdAt: time(n), ahead: n, behind: 0, pullRequest: null, running: false, needsInput: false }))])),
    /** List name -> its rows' places, once it has its own order. */
    positions: new Map(),
    questions: [], approvals: [],
    /** Answers a change of order instead of the server's rules: { status, json }, or a promise of it. */
    refuse: null,
  }
  const codingRows = (project) => state.coding.get(project) ?? []
  const rows = (list) => list === 'chats' ? app.conversations.map((chat) => ({ id: chat.id, activity: micro(chat.lastActivityAt), created: micro(chat.createdAt) }))
    : list === 'projects' ? state.projects.map((project) => ({ id: project.id, created: micro(project.createdAt), activity: Math.max(micro(project.createdAt), ...codingRows(project.id).map((row) => micro(row.lastActivityAt))) }))
      : codingRows(list).map((row) => ({ id: row.conversationId, activity: micro(row.lastActivityAt), created: micro(row.createdAt) }))
  const place = (list, row) => state.positions.has(list) ? state.positions.get(list).get(row.id) ?? row.created : row.activity
  const ordered = (list) => rows(list).map((row) => ({ id: row.id, at: place(list, row) })).sort((left, right) => right.at - left.at || (left.id < right.id ? 1 : -1))
  const position = (list, id) => state.positions.has(list) ? place(list, rows(list).find((row) => row.id === id)) : null
  const announce = (value) => app.notify('conversations-changed', value)

  function move(list, { id, after }) {
    const others = ordered(list).filter((row) => row.id !== id)
    const at = after === null ? -1 : others.findIndex((row) => row.id === after)
    if (after !== null && at < 0) return { status: 409, json: { error: 'The list has changed. Try again.' } }
    const above = others[at], below = others[at + 1]
    const reordered = !state.positions.has(list) || above !== undefined && below !== undefined && above.at - below.at < 2
    if (reordered) {
      const all = ordered(list), top = all[0].at
      state.positions.set(list, new Map(all.map((row, n) => [row.id, top - n * 1_000_000])))
      const placed = ordered(list).filter((row) => row.id !== id)
      set(placed[at], placed[at + 1])
    } else set(above, below)
    function set(upper, lower) {
      state.positions.get(list).set(id, !upper ? Math.max(Date.now() * 1_000, others[0].at + 1) : !lower ? upper.at - 1_000_000 : lower.at + Math.floor((upper.at - lower.at) / 2))
    }
    const placed = position(list, id)
    announce(reordered ? { change: 'reordered', list } : { change: 'moved', list, itemId: id, position: placed })
    return { json: { positions: reordered ? Object.fromEntries(state.positions.get(list)) : { [id]: placed } } }
  }

  app.intercept(async ({ method, path, search }, body) => {
    const url = new URL(path + search, 'https://localhost'), list = /^\/api\/list-orders\/(.+)$/.exec(path)?.[1]
    if (list) {
      const refused = await state.refuse
      if (refused) return refused
      if (method === 'PUT') return move(list, body)
      if (state.positions.delete(list)) announce({ change: 'reordered', list })
      return { status: 204 }
    }
    if (path === '/api/conversations' && method === 'GET') {
      const ids = url.searchParams.get('ids')?.split(','), own = state.positions.has('chats'), limit = Number(url.searchParams.get('limit') ?? 50), before = url.searchParams.get('before')
      const answer = (id) => { const chat = app.conversations.find((item) => item.id === id); return chat && { ...chat, ...(own ? { position: position('chats', id) } : {}) } }
      if (ids) return { json: { conversations: ids.map(answer).filter(Boolean), nextCursor: null } }
      // A page begins below a place, as the server's cursor says it, whatever moved since.
      const [at, below] = before?.split('_') ?? [], rest = ordered('chats').filter((row) => before === null || row.at < Number(at) || row.at === Number(at) && row.id < below), page = rest.slice(0, limit)
      return { json: { conversations: page.map((row) => answer(row.id)), nextCursor: limit < rest.length ? `${page.at(-1).at}_${page.at(-1).id}` : null } }
    }
    if (path === '/api/notifications/state/v2') return { json: attentionPage(url, state.questions, state.approvals) }
    if (path === '/api/projects') return { json: state.projects.map((project) => ({ ...project, conversationCount: codingRows(project.id).length, position: position('projects', project.id),
      lastActivityAt: codingRows(project.id).map((row) => row.lastActivityAt).sort().at(-1) ?? null })) }
    const [, project, tail] = /^\/api\/projects\/([^/]+)\/(.+)$/.exec(path) ?? []
    if (tail === 'conversations') return { json: codingRows(project).map((row) => ({ ...row, position: position(project, row.conversationId) })) }
    if (tail === 'upstream') return { json: { projectId: project, configured: false, url: null, repositoryOwner: null, repositoryName: null, defaultBranch: null, branchPrefix: null, defaultBranchPrefix: 'harness/',
      autoUpdatePullRequests: false, fetchIntervalSeconds: null, credentialConfigured: false, credentialUsable: false, credentialUpdatedAt: null, credentialExpiresAt: null, credentialStorageAvailable: true, revision: null, lastFetch: null } }
    return undefined
  })
  return { app, state, move, announce, order: (list) => ordered(list).map((row) => row.id) }
}
