import assert from 'node:assert/strict'
import test from 'node:test'
import type { McpConversationServer, McpConversationTool } from './mcp.ts'
import { createMcpSwitches, mcpSwitchNote, type McpSwitchState } from './mcpSwitches.ts'

const pause = (ms: number) => new Promise(resolve => setTimeout(resolve, ms))

test('switches flicked one after the other are one save, and one flicked back asks for nothing', async () => {
  const saves: unknown[] = []
  let state: McpSwitchState | null = null
  const switches = createMcpSwitches({ save: async servers => { saves.push(servers) }, failure: String, changed: next => { state = next }, gather: 15 })
  switches.set('a', true, false)
  assert.equal(state!.wanted.get('a'), true, 'shown at once')
  switches.set('b', false, true)
  switches.set('c', true, false)
  switches.set('c', false, false)
  await pause(40)
  assert.deepEqual(saves, [[{ serverId: 'a', enabled: true }, { serverId: 'b', enabled: false }]])
  assert.deepEqual([state!.wanted.size, state!.error], [0, null])
  switches.set('a', false, true)
  switches.set('a', true, true)
  await pause(40)
  assert.equal(saves.length, 1)
})

test('a switch during a save is saved after it, and one that fails goes back and says why', async () => {
  const saves: { serverId: string; enabled: boolean }[][] = []
  const answers: { resolve: () => void; reject: (reason: Error) => void }[] = []
  let state: McpSwitchState | null = null
  const switches = createMcpSwitches({
    save: servers => { saves.push(servers); return new Promise<void>((resolve, reject) => answers.push({ resolve, reject })) },
    failure: reason => (reason as Error).message, changed: next => { state = next }, gather: 5,
  })
  switches.set('a', true, false)
  switches.flush()
  // Back off before the answer: the server is about to have it on, so it has to be told.
  switches.set('a', false, false)
  await pause(15)
  assert.equal(saves.length, 1, 'one save at a time')
  answers[0]!.resolve()
  await pause(0)
  assert.deepEqual(saves, [[{ serverId: 'a', enabled: true }], [{ serverId: 'a', enabled: false }]])
  answers[1]!.reject(new Error('The database is not available.'))
  await pause(0)
  assert.deepEqual([state!.wanted.size, state!.error], [0, 'The database is not available.'])
})

test('each server says why it cannot serve the conversation, or its tools and their size', () => {
  const tool = (name: string, more: Partial<McpConversationTool> = {}): McpConversationTool =>
    ({ name, description: null, enabled: true, unavailableReason: null, tokenEstimate: 1_000, ...more }) as McpConversationTool
  const server = (more: Partial<McpConversationServer> = {}): McpConversationServer =>
    ({ serverId: 'a', name: 'tracker', status: 'connected', enabled: true, removed: false, credentialMode: 'shared', ownCredential: null,
      tools: [tool('one'), tool('two', { enabled: false, tokenEstimate: 500 }), tool('three', { unavailableReason: 'Awaiting approval' })], ...more }) as McpConversationServer
  const note = (more: Partial<McpConversationServer> = {}, on = true) => { const value = mcpSwitchNote(server(more), on); return [value.text, value.attention] }
  assert.deepEqual(note(), ['1 of 2 tools · ~1k tokens', false])
  assert.deepEqual(note({}, false), ['2 tools', false])
  assert.deepEqual(note({ tools: [tool('one', { enabled: false })] }), ['No tools chosen', false])
  assert.deepEqual(note({ status: 'disabled' }), ['Switched off by an Administrator', false])
  assert.deepEqual(note({ status: 'failed' }), ['Not reachable · 1 of 2 tools · ~1k tokens', true])
  assert.deepEqual(note({ status: 'sign_in_required' }, false), ['Needs sign-in · 2 tools', false])
  assert.deepEqual(note({ credentialMode: 'per_account', ownCredential: false, ownCredentialKind: 'credential' }), ['Needs your credential', true])
  assert.deepEqual(note({ removed: true, status: 'disabled' }), ['Removed by an Administrator', true])
})
