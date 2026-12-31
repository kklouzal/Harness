import assert from 'node:assert/strict'
import { readFileSync, readdirSync } from 'node:fs'
import test from 'node:test'
import { accountProviderPaths, decodeAccountProviders } from './accountApi.ts'

const kind = (overrides: Record<string, unknown> = {}) => ({
  kind: 'codex', displayName: 'Codex',
  status: { state: 'unknown', accountType: null, displayIdentifier: null, planType: null, refreshFailed: false, verifiedAt: null },
  models: [], configurations: [], ...overrides,
})
const providers = (overrides: Record<string, unknown> = {}) => ({
  kinds: [kind()], defaultChat: { personalProviderId: null, instanceDefault: null, options: [] }, ...overrides,
})

test('account providers decode last-known state and bound the model options', () => {
  const models = Array.from({ length: 150 }, (_, index) => ({ id: `m${index}`, displayName: null }))
  const decoded = decodeAccountProviders(providers({
    kinds: [kind({
      status: { state: 'signed_in', accountType: 'chatgpt', displayIdentifier: 'me@example.test', planType: 'pro', refreshFailed: true, verifiedAt: '2026-11-05T00:00:00Z' },
      models,
      configurations: [{ id: 'c1', name: 'Mine', model: 'm1', requestTimeoutSeconds: 120, enabled: true, displayOrder: 0, isPersonalDefaultChat: true }],
    })],
    defaultChat: {
      personalProviderId: 'c1',
      instanceDefault: { id: 's1', name: 'Shared', type: 'vllm', model: 'x', scope: 'instance' },
      options: [{ id: 'c1', name: 'Mine', type: 'codex', model: 'm1', scope: 'personal' }],
    },
  }))
  assert.equal(decoded.kinds[0]!.models.length, 100)
  assert.equal(decoded.kinds[0]!.status.refreshFailed, true)
  assert.equal(decoded.defaultChat.instanceDefault!.scope, 'instance')
})

test('only the two personal kinds are accepted, and malformed state is refused', () => {
  assert.throws(() => decodeAccountProviders(providers({ kinds: [kind({ kind: 'vllm' })] })), /invalid response/)
  assert.throws(() => decodeAccountProviders(providers({ kinds: [kind({ status: { state: 'live' } })] })), /invalid response/)
  assert.throws(() => decodeAccountProviders(null), /invalid response/)
})

test('account provider routes encode their arguments', () => {
  assert.equal(accountProviderPaths.refresh('claude-code'), '/api/account/providers/claude-code/refresh')
  assert.equal(accountProviderPaths.erase('claude-code'), '/api/account/providers/claude-code/erase')
  assert.equal(accountProviderPaths.defaultChat('a/b'), '/api/providers/default-chat/a%2Fb')
  assert.equal(accountProviderPaths.defaultChat(), '/api/providers/default-chat')
})

test('a saved Chat preference that can no longer be used is reported, and absent from older servers', () => {
  const stale = { id: 'p1', name: 'Old vLLM', type: 'vllm', model: 'qwen', scope: 'instance' }
  assert.deepEqual(decodeAccountProviders(providers({ defaultChat: { personalProviderId: null, instanceDefault: null, options: [], personalUnavailable: stale } }))
    .defaultChat.personalUnavailable, stale)
  assert.equal(decodeAccountProviders(providers()).defaultChat.personalUnavailable, null)
  assert.throws(() => decodeAccountProviders(providers({ defaultChat: { personalProviderId: null, instanceDefault: null, options: [], personalUnavailable: { id: 'p1' } } })),
    /invalid response/)
})

test('own profile carries the confirmed recovery address, and an older server without the field reads as none', async () => {
  const { decodeOwnProfile } = await import('./accountApi.ts')
  const base = { id: 'a', username: 'alice', displayName: 'Alice', role: 'User', recoveryEmailConfirmed: true, cloakUserId: null }
  assert.equal(decodeOwnProfile({ ...base, recoveryEmail: 'alice@example.com' }).recoveryEmail, 'alice@example.com')
  assert.equal(decodeOwnProfile({ ...base, recoveryEmailConfirmed: false, recoveryEmail: null }).recoveryEmail, null)
  assert.equal(decodeOwnProfile(base).recoveryEmail, null)
  assert.throws(() => decodeOwnProfile({ ...base, recoveryEmail: 7 }), /invalid response/)
  assert.equal(decodeOwnProfile({ ...base, cloakUserId: '0f8fad5bd9cb469fa16570867728950e' }).cloakUserId, '0f8fad5bd9cb469fa16570867728950e')
  assert.throws(() => decodeOwnProfile({ ...base, cloakUserId: '0F8FAD5B-D9CB-469F-A165-70867728950E' }), /invalid response/)
  assert.throws(() => decodeOwnProfile({ ...base, cloakUserId: undefined }), /invalid response/)
})

test('a session is named by its browser and operating system, not by the raw user agent', async () => {
  const { sessionClientName } = await import('./accountApi.ts')
  const cases: [string | null, string | null][] = [
    ['Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/142.0.0.0 Safari/537.36', 'Chrome on Windows'],
    ['Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/142.0.0.0 Safari/537.36 Edg/142.0.0.0', 'Edge on Windows'],
    ['Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) HarnessCompanion/1.2.3+0a1b2c3d4e5f Chrome/142', 'Harness Companion on Windows'],
    ['Mozilla/5.0 (X11; Linux x86_64; rv:144.0) Gecko/20100101 Firefox/144.0', 'Firefox on Linux'],
    ['Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/19.0 Safari/605.1.15', 'Safari on macOS'],
    ['Mozilla/5.0 (iPhone; CPU iPhone OS 19_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/19.0 Mobile/15E148 Safari/604.1', 'Safari on iOS'],
    ['Mozilla/5.0 (Linux; Android 16; Pixel 9) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/142.0.0.0 Mobile Safari/537.36', 'Chrome on Android'],
    ['Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/142.0.0.0 Safari/537.36 OPR/120.0.0.0', 'Opera on Linux'],
    ['curl/8.5.0', null],
    ['', null],
    [null, null],
  ]
  for (const [agent, expected] of cases) assert.equal(sessionClientName(agent), expected, String(agent))
})

test('a settlement blocker reads as words, and an unknown code as itself', async () => {
  const { settlementBlockerText } = await import('./accountApi.ts')
  assert.equal(settlementBlockerText('runs_active'), 'its runs are ending')
  assert.equal(settlementBlockerText('share_still_mounted'), 'a project share is still mounted')
  assert.equal(settlementBlockerText('some_new_blocker'), 'some_new_blocker')
})

test('the audit query carries its filters only when set, and an account row carries its last sign-in', async () => {
  const { auditQuery, decodeManagedAccounts } = await import('./accountApi.ts')
  assert.equal(auditQuery(100, null, '', ''), '/api/admin/audit?limit=100')
  assert.equal(auditQuery(100, 42, 'session', 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'), '/api/admin/audit?limit=100&before=42&area=session&account=aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa')
  const row = { id: 'a', username: 'alice', displayName: 'Alice', role: 'User', state: 'active', settlement: null, createdAt: '2026-11-01T00:00:00Z',
    activatedAt: null, recoveryEmailConfirmed: false, networkAllowlist: [] }
  const [signedIn, older] = decodeManagedAccounts([{ ...row, lastSignInAt: '2026-11-09T08:00:00Z' }, row])
  assert.equal('removed' in signedIn! ? null : signedIn!.lastSignInAt, '2026-11-09T08:00:00Z')
  assert.equal('removed' in older! ? 'x' : older!.lastSignInAt, null, 'a server without the field reads as no sign-in recorded')
  assert.throws(() => decodeManagedAccounts([{ ...row, lastSignInAt: 'yesterday' }]), /invalid response/)
})

// The areas are read from the server's sources, so an action in a new area cannot ship without its filter.
test('every audited area has a filter', async () => {
  const { auditAreas } = await import('./accountApi.ts')
  const root = new URL('../../src/Harness.Server/', import.meta.url)
  const areas = new Set<string>()
  for (const file of readdirSync(root, { recursive: true, encoding: 'utf8' })) {
    if (!file.endsWith('.cs') || /^(bin|obj)\b/.test(file)) continue
    const source = readFileSync(new URL(file, root), 'utf8')
    for (const call of source.matchAll(/\b\w*AuditAsync\(/g))
      for (const action of source.slice(call.index, call.index + 200).matchAll(/"([a-z_]+)\.[a-z_]+(?:\.[a-z_]+)*"/g)) areas.add(action[1]!)
  }
  assert.deepEqual([...areas].sort(), auditAreas.map((area) => area.value).sort())
})

test('a Cloak user id is normalized the way the server stores it', async () => {
  const { normalizeCloakUserId } = await import('./accountApi.ts')
  assert.equal(normalizeCloakUserId(' 0F8FAD5B-D9CB-469F-A165-70867728950E '), '0f8fad5bd9cb469fa16570867728950e')
  assert.equal(normalizeCloakUserId('0f8fad5bd9cb469fa16570867728950e'), '0f8fad5bd9cb469fa16570867728950e')
  assert.equal(normalizeCloakUserId('   '), '')
  for (const invalid of ['alice', '0f8fad5bd9cb469fa16570867728950', '0f8fad5b-d9cb469f-a165-70867728950e', '0f8fad5bd9cb469fa16570867728950g'])
    assert.equal(normalizeCloakUserId(invalid), null, invalid)
})
