import test from 'node:test'
import assert from 'node:assert/strict'
import * as filesystem from 'node:fs/promises'
import { mkdtemp, mkdir, readFile, rm, writeFile } from 'node:fs/promises'
import { constants } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { spawnSync } from 'node:child_process'
import { fileKeystore } from '@cloak-software/bot-sdk'
import { createCheckedKeystore, inspectKeystoreIdentity, createDurableFileKeystore, loginWithCanonicalKeystore } from './keystore.mjs'

function checked(adapter, expected, required = false) {
  let report
  const observed = new Promise(resolve => { report = resolve })
  return Object.assign(createCheckedKeystore(adapter, expected, required, report), { failureObserved: observed })
}

async function assertHeldSave(store, text) {
  let finished = false
  store.write(text).then(() => { finished = true }, () => { finished = true })
  let timer
  try {
    await Promise.race([store.failureObserved, new Promise((_, reject) => {
      timer = setTimeout(() => reject(new Error('Owned persistence fault was not observed')), 5000)
    })])
  } finally { clearTimeout(timer) }
  assert.equal(finished, false, 'SDK must not resume to first write-once publication')
  assert.throws(() => store.assertHealthy(), /persistence failed/)
  // This is a pure process-lifetime promise after filesystem handles are joined;
  // supervisor.test exercises physical termination of the real blocked SDK owner.
}

const state = (botId = 'a-b', identity = 'private identity') => JSON.stringify({
  botId, identity, keys: { target: { 1: 'key', 2: 'new key' } }, peers: { nested: { identity: 'not top-level', botId: 'another' } },
})

test('critical metadata scanner ignores historical/nested fields and handles escaped text', () => {
  const text = state('a-b', 'private \\"{}[,]é')
  assert.deepEqual({ ...inspectKeystoreIdentity(text) }, { botId: 'a-b', identity: 'private \\"{}[,]é' })
  const reordered = '{"history":[{"botId":"ignored"}],"identity":"{\\"private\\":true}","botId":"a-b"}'
  assert.equal(inspectKeystoreIdentity(reordered).botId, 'a-b')
})

for (const text of [
  '{"botId":"a","botId":"b","identity":"private"}',
  '{"b\\u006ftId":"a","botId":"b","identity":"private"}',
  '{"botId":"a","identity":"private","identity":null}',
  '{"botId":"a"}', '{"identity":"private"}',
  '{"botId":true,"identity":"private"}', '{"botId":"a","identity":{}}',
  '{"botId":"a","identity":"\\ud800"}', '{"botId":"a","identity":"\\u0000"}',
  '{"botId":"a","identity":"private secret',
]) test('invalid critical metadata fails without exposing private content: ' + Buffer.from(text).toString('hex').slice(0, 16), () => {
  assert.throws(() => inspectKeystoreIdentity(text), error =>
    /identity metadata is invalid/.test(error.message) && !error.message.includes('private secret'))
})

test('wrong canonical bot and missing retained identity are rejected before SDK load/generation', async () => {
  for (const text of [state('another'), state('a-b', null), state(null, null), null]) {
    let writes = 0
    const store = createCheckedKeystore({ read: async () => text, write: async () => writes++, describe: () => 'test' }, 'ab', true)
    await assert.rejects(store.read(), /unreadable or inconsistent/)
    assert.equal(writes, 0)
  }
})

test('even an existing unowned empty identity file cannot authorize regeneration', async () => {
  const store = createCheckedKeystore({ read: async () => state(null, null), describe: () => 'test' }, 'ab')
  await assert.rejects(store.read(), /unreadable or inconsistent/)
})

test('the established same-bot private identity cannot be replaced', async () => {
  let writes = 0
  const store = checked({ read: async () => state(), write: async () => writes++, describe: () => 'test' }, 'ab')
  await store.read()
  await assertHeldSave(store, state('ab', 'replacement private identity'))
  assert.equal(writes, 0)
})

test('first identity can be stored, but later identity erasure and swallowed write failure remain fatal', async () => {
  let stored = null, writes = 0
  const store = checked({ read: async () => stored, write: async text => { stored = text; writes++ }, describe: () => 'test' }, 'ab')
  assert.equal(await store.read(), null)
  await store.write(state())
  await assertHeldSave(store, state('ab', null))
  assert.equal(writes, 1)
  assert.equal(stored, state())
  assert.throws(() => store.assertHealthy(), /persistence failed/)
  await store.read()
  assert.throws(() => store.assertHealthy(), /persistence failed/, 'later successful reads do not erase failed persistence')
})

test('SDK adapter I/O failure is retained with safe public diagnostic and no canonical replacement', async () => {
  const root = await mkdtemp(join(tmpdir(), 'harness-keystore-'))
  const path = join(root, 'keys.json')
  try {
    await writeFile(path, state(), { mode: 0o600 })
    // Owned empty directory forces the pinned SDK's temporary-file write to
    // fail; no permissions or production files are changed.
    await mkdir(path + '.tmp')
    const store = checked(fileKeystore(path), 'ab', true)
    assert.equal(await store.read(), state())
    await assertHeldSave(store, state())
    assert.throws(() => store.assertHealthy(), error =>
      !error.message.includes('private identity') && !error.message.includes(path))
    assert.equal(await readFile(path, 'utf8'), state())
  } finally { await rm(root, { recursive: true }) }
})

test('foreign adapter read details never become public authentication diagnostics', async () => {
  const store = createCheckedKeystore({ read: async () => { throw new Error('private key bytes') }, describe: () => 'test' }, 'ab')
  await assert.rejects(store.read(), error => !error.message.includes('private key bytes'))
})

for (const loginCode of [undefined, -2, -12]) test(`SDK private parser/login cause stays private while typed code ${loginCode} survives`, async () => {
  const store = createCheckedKeystore({}, 'ab')
  const reason = Object.assign(new Error('PRIVATE_KEY_JSON_PARSER_SNIPPET'), { loginCode })
  await assert.rejects(loginWithCanonicalKeystore({ login: async () => { throw reason } }, store), error =>
    !error.message.includes('PRIVATE_KEY_JSON_PARSER_SNIPPET') && error.cause === undefined && error.loginCode === loginCode)
  assert.throws(() => store.assertHealthy(), error => !error.message.includes('PRIVATE_KEY_JSON_PARSER_SNIPPET') && error.cause === undefined)
})

test('actual pinned SDK swallowed writer failure cannot print private causes to stderr or prove persistence', () => {
  const checkedModule = new URL('./keystore.mjs', import.meta.url).href
  const script = `import{KeyManager}from'@cloak-software/bot-sdk';import{createCheckedKeystore}from${JSON.stringify(checkedModule)};
    const store=createCheckedKeystore({read:async()=>${JSON.stringify(state())},write:async()=>{throw new Error('PRIVATE_KEY_FAULT_SENTINEL')},describe:()=> 'owned test'},'ab',true);
    const manager=new KeyManager({}, {importPeers(){},exportPeers(){return{}}}, {keystore:store,debug:true});
    await manager.load();manager.setKey('target',Buffer.alloc(32),3);await new Promise(resolve=>setImmediate(resolve));
    let rejected=false;try{store.assertHealthy()}catch(error){rejected=true;console.error(error.message)}if(!rejected)process.exitCode=1;`
  const receipt = spawnSync(process.execPath, ['--input-type=module', '--eval', script], {
    cwd: new URL('.', import.meta.url), encoding: 'utf8', timeout: 5000, maxBuffer: 16384,
  })
  assert.equal(receipt.error, undefined)
  assert.equal(receipt.status, 0, receipt.stderr)
  assert.equal(receipt.signal, null)
  assert.match(receipt.stderr, /canonical keystore persistence failed/)
  assert.ok(!receipt.stderr.includes('PRIVATE_KEY_FAULT_SENTINEL'))
  assert.ok(!receipt.stdout.includes('PRIVATE_KEY_FAULT_SENTINEL'))
})

test('owned durable file adapter syncs file before rename and private parent afterward', async () => {
  const root = await mkdtemp(join(tmpdir(), 'harness-durable-key-'))
  const path = join(root, 'keys.json'), events = []
  const io = { ...filesystem,
    async open(name, flags, mode) {
      const handle = await filesystem.open(name, flags, mode)
      const directory = Boolean(flags & constants.O_DIRECTORY)
      return new Proxy(handle, { get(target, property) {
        if (property === 'sync') return async () => { events.push(directory ? 'parent-sync' : 'file-sync'); await target.sync() }
        const value = Reflect.get(target, property, target)
        return typeof value === 'function' ? value.bind(target) : value
      } })
    },
    async rename(from, to) { events.push('rename'); await filesystem.rename(from, to) },
  }
  try {
    const store = createDurableFileKeystore(path, io)
    await store.write(state())
    assert.deepEqual(events, ['file-sync', 'rename', 'parent-sync'])
    assert.equal(await store.read(), state())
    assert.deepEqual(events.slice(3), ['file-sync', 'parent-sync'])
    assert.equal((await filesystem.stat(path)).mode & 0o777, 0o600)
  } finally { await rm(root, { recursive: true }) }
})

for (const stage of ['file-sync', 'rename', 'rename-response', 'parent-sync']) test(`durability fault at ${stage} never reports success or restores overwritten state`, async () => {
  const root = await mkdtemp(join(tmpdir(), 'harness-key-fault-'))
  const path = join(root, 'keys.json')
  const io = { ...filesystem,
    async open(name, flags, mode) {
      const handle = await filesystem.open(name, flags, mode)
      const directory = Boolean(flags & constants.O_DIRECTORY)
      return new Proxy(handle, { get(target, property) {
        if (property === 'sync') return async () => {
          if ((directory ? 'parent-sync' : 'file-sync') === stage) throw new Error('owned sync fault')
          await target.sync()
        }
        const value = Reflect.get(target, property, target)
        return typeof value === 'function' ? value.bind(target) : value
      } })
    },
    async rename(from, to) {
      if (stage === 'rename') throw new Error('owned rename fault')
      await filesystem.rename(from, to)
      if (stage === 'rename-response') throw new Error('owned rename response fault')
    },
  }
  try {
    await writeFile(path, state(), { mode: 0o600 })
    const store = createDurableFileKeystore(path, io)
    const updated = JSON.stringify({ ...JSON.parse(state()), epochs: { target: 3 } })
    await assert.rejects(store.write(updated), /owned .* fault/)
    const replacement = stage === 'parent-sync' || stage === 'rename-response'
    assert.equal(await readFile(path, 'utf8'), replacement ? updated : state())
    assert.deepEqual((await filesystem.readdir(root)).sort(), ['keys.json'])
    // Only a new successful actual file+parent sync can certify a previously
    // ambiguous canonical replacement; content equality alone cannot.
    assert.equal(await createDurableFileKeystore(path).read(), replacement ? updated : state())
  } finally { await rm(root, { recursive: true }) }
})
