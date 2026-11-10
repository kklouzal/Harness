import test, { before, after } from 'node:test'
import assert from 'node:assert/strict'
import { spawn } from 'node:child_process'
import { once } from 'node:events'
import { mkdtemp, open, readFile, rm } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { createHash, randomUUID } from 'node:crypto'

let directory, executable, bootstrapFailureExecutable
const live = new Set()
const delay = ms => new Promise(resolve => setTimeout(resolve, ms))
async function bounded(work, milliseconds = 8000) {
  let timer
  try { return await Promise.race([work, new Promise((_, reject) => { timer = setTimeout(() => reject(new Error('Owned native fixture deadline expired')), milliseconds) })]) }
  finally { clearTimeout(timer) }
}
before(async () => {
  directory = await mkdtemp(join(tmpdir(), 'harness-cloak-native-'))
  executable = join(directory, 'supervisor')
  const source = new URL('./supervisor.c', import.meta.url)
  const packaged = process.env.HARNESS_TEST_CLOAK_SUPERVISOR
  const packagedFailure = process.env.HARNESS_TEST_CLOAK_BOOTSTRAP_FAILURE
  assert.equal(Boolean(packaged), Boolean(packagedFailure), 'Packaged native fixtures require both explicit binaries')
  if (packaged) {
    executable = packaged
    bootstrapFailureExecutable = packagedFailure
    console.log(JSON.stringify({ check: 'Actual packaged Cloak native supervisor', node: process.version,
      binarySha256: createHash('sha256').update(await readFile(executable)).digest('hex'),
      sourceSha256: createHash('sha256').update(await readFile(source)).digest('hex'),
      limits: 'Explicit production helper and independently compiled bootstrap fault fixture; no compiler substitution or remote service.' }))
    return
  }
  const compiler = spawn('gcc', ['-O2', '-Wall', '-Wextra', '-Werror', '-o', executable, source.pathname], { stdio: ['ignore', 'pipe', 'pipe'] })
  let diagnostic = ''
  for (const stream of [compiler.stdout, compiler.stderr]) stream.on('data', bytes => { diagnostic += bytes.toString(); assert.ok(diagnostic.length <= 16384) })
  const [code] = await bounded(once(compiler, 'close'), 30000)
  assert.equal(code, 0, diagnostic)
  bootstrapFailureExecutable = join(directory, 'supervisor-bootstrap-failure')
  const failingCompiler = spawn('gcc', ['-O2', '-Wall', '-Wextra', '-Werror', '-o', bootstrapFailureExecutable,
    new URL('./supervisor-bootstrap-fixture.c', import.meta.url).pathname], { stdio: ['ignore', 'pipe', 'pipe'] })
  let failingDiagnostic = ''
  for (const stream of [failingCompiler.stdout, failingCompiler.stderr]) stream.on('data', bytes => {
    failingDiagnostic += bytes.toString(); assert.ok(failingDiagnostic.length <= 16384)
  })
  assert.equal((await bounded(once(failingCompiler, 'close'), 30000))[0], 0, failingDiagnostic)
  console.log(JSON.stringify({ check: 'Cloak native supervisor fixture', node: process.version,
    sourceSha256: createHash('sha256').update(await readFile(source)).digest('hex'),
    limits: 'Owned isolated children; no live SDK room or production endpoint.' }))
})
after(async () => {
  // Only this validated mkdtemp root is removed, after every owned process has
  // confirmed close. Failure deliberately preserves unknown owners/artifacts.
  assert.equal(live.size, 0, 'Unconfirmed native fixture owners remain; artifacts preserved')
  await rm(directory, { recursive: true })
})
async function fixture(script, { initial = '00', mode = 0o600, binary = executable } = {}) {
  const path = join(directory, `${randomUUID()}.settlement`)
  const file = await open(path, 'wx+', mode)
  await file.write(initial, 0, 'utf8')
  await file.sync()
  const child = spawn(binary, [path, process.execPath, '--eval', script], { stdio: ['pipe', 'pipe', 'pipe'] })
  live.add(child)
  let output = '', error = ''
  child.stdout.on('data', bytes => { output += bytes.toString(); assert.ok(output.length <= 16384) })
  child.stderr.on('data', bytes => { error += bytes.toString(); assert.ok(error.length <= 16384) })
  const closed = once(child, 'close').then(receipt => { live.delete(child); return receipt })
  async function state() {
    const bytes = Buffer.alloc(3)
    const { bytesRead } = await file.read(bytes, 0, 3, 0)
    assert.equal(bytesRead, initial.length)
    return bytes.toString('utf8', 0, bytesRead)
  }
  // The poll ends with the deadline: a poll left running after a failed wait keeps this test process alive forever.
  async function wait(predicate) {
    let expired = false
    try { await bounded((async () => { while (!expired && !await predicate()) await delay(10) })()) }
    finally { expired = true }
  }
  return { child, path, file, closed, state, wait, output: () => output, error: () => error,
    async stop() {
      if (child.exitCode === null && child.signalCode === null) {
        await file.write('C', 1, 'utf8')
        await bounded(closed)
      }
      await file.close()
    },
  }
}

for (const code of [0, 7, 125]) test(`exit${code} is distinct from actual settlement proof`, async () => {
  const f = await fixture(`process.stdin.on('data',()=>process.exit(${code}))`)
  try {
    await f.wait(async () => (await f.state())[0] === 'R')
    assert.equal((await f.state())[0], 'R')
    f.child.stdin.write('exit')
    assert.equal((await bounded(f.closed))[0], code)
    assert.equal((await f.state())[0], 'S')
  } finally { await f.stop() }
})

test('leader exit/stdout EOF keep its zombie identity held until a surviving descendant is killed and joined', async () => {
  const script = `const{spawn}=require('node:child_process');const child=spawn(process.execPath,['--eval',"process.on('SIGTERM',()=>{});setInterval(()=>{},1000)"],{stdio:['ignore','pipe','ignore']});child.stdout.on('data',()=>{});setTimeout(()=>{process.stdout.write(JSON.stringify({leader:process.pid,descendant:child.pid})+'\\n',()=>process.exit(0))},250)`
  const f = await fixture(script)
  try {
    await f.wait(() => f.output().includes('\n'))
    const ids = JSON.parse(f.output().trim())
    await f.wait(async () => {
      const stat = await readFile(`/proc/${ids.leader}/stat`, 'utf8')
      return stat.slice(stat.lastIndexOf(')') + 2).startsWith('Z ')
    })
    assert.equal((await f.state())[0], 'R', 'EOF/parent exit cannot publish proof early')
    const descendant = await readFile(`/proc/${ids.descendant}/stat`, 'utf8')
    assert.equal(Number(descendant.slice(descendant.lastIndexOf(')') + 2).split(' ')[2]), ids.leader)
    await bounded(f.closed)
    assert.equal((await f.state())[0], 'S')
    await assert.rejects(readFile(`/proc/${ids.leader}/stat`), error => error.code === 'ENOENT')
    await assert.rejects(readFile(`/proc/${ids.descendant}/stat`), error => error.code === 'ENOENT')
  } finally { await f.stop() }
})

test('control cancellation kills an ignoring leader and descendants, then publishes independent proof', async () => {
  const f = await fixture(`const{spawn}=require('node:child_process');process.on('SIGTERM',()=>{});const child=spawn(process.execPath,['--eval',"process.on('SIGTERM',()=>{});setInterval(()=>{},1000)"],{stdio:'ignore'});setTimeout(()=>process.stdout.write(JSON.stringify({leader:process.pid,descendant:child.pid})+'\\n'),250);setInterval(()=>{},1000)`)
  try {
    await f.wait(() => f.output().includes('\n'))
    const ids = JSON.parse(f.output().trim())
    await f.file.write('C', 1, 'utf8')
    const [code] = await bounded(f.closed)
    assert.equal(code, 137)
    assert.equal((await f.state())[0], 'S')
    for (const pid of [ids.leader, ids.descendant]) await assert.rejects(readFile(`/proc/${pid}/stat`), error => error.code === 'ENOENT')
  } finally { await f.stop() }
})

test('proof FD is not inherited by Node and proof inode stays authoritative across path replacement', async () => {
  const f = await fixture(`const fs=require('node:fs');const paths=fs.readdirSync('/proc/self/fd').flatMap(fd=>{try{return[fs.readlinkSync('/proc/self/fd/'+fd)]}catch{return[]}});process.stdout.write(JSON.stringify(paths)+'\\n');process.stdin.on('data',()=>process.exit(0))`)
  try {
    await f.wait(() => f.output().includes('\n'))
    assert.ok(!JSON.parse(f.output().trim()).includes(f.path))
    await rm(f.path)
    const replacement = await open(f.path, 'wx', 0o600)
    await replacement.write('R0')
    await replacement.close()
    await bounded(f.closed)
    assert.equal((await f.state())[0], 'S', 'retained inode carries actual proof')
    assert.equal(await readFile(f.path, 'utf8'), 'R0', 'unrelated replacement is not proof')
  } finally { await f.stop() }
})

test('malformed or nonprivate initial proof rejects before the fixture command executes', async () => {
  for (const options of [{ initial: 'wrong' }, { mode: 0o644 }]) {
    const f = await fixture("process.stdout.write('must-not-execute')", options)
    try {
      assert.equal((await bounded(f.closed))[0], 125)
      assert.equal(f.output(), '')
      assert.match(f.error(), /proof file is invalid/)
    } finally { await f.stop() }
  }
})

test('withheld parent exec grant prevents all Node effects after readiness setup failure', async () => {
  const f = await fixture("process.stdout.write('must-not-execute');require('node:child_process').spawn(process.execPath,['--eval','setInterval(()=>{},1000)'])",
    { binary: bootstrapFailureExecutable })
  try {
    assert.equal((await bounded(f.closed))[0], 125)
    assert.equal(f.output(), '')
    assert.equal((await f.state())[0], 'S', 'only the never-executed exact bootstrap child was joined')
  } finally { await f.stop() }
})

test('failed first durable save fences actual SDK publication until native physical settlement', async () => {
  const sdk = new URL('./node_modules/@cloak-software/bot-sdk/dist/index.js', import.meta.url).href
  const owned = new URL('./keystore.mjs', import.meta.url).href
  const script = `process.on('SIGTERM',()=>{});setInterval(()=>{},1000);
    (async()=>{const{KeyManager}=await import(${JSON.stringify(sdk)});const{createCheckedKeystore}=await import(${JSON.stringify(owned)});
      let publications=0,fatal=false;const report=()=>process.stdout.write(JSON.stringify({pid:process.pid,fatal,publications})+'\\n');
      const store=createCheckedKeystore({read:async()=>null,write:async()=>{throw new Error('PRIVATE_FAULT_NOT_FOR_STDERR')},describe:()=> 'owned fixture'},'ab',false,()=>{fatal=true;report()});
      const signal={async initIdentity(){},setLocalUserId(){},exportIdentity(){return 'fixture private identity'},exportPeers(){return{}},importPeers(){}};
      const manager=new KeyManager({async request(){publications++;return[]} },signal,{keystore:store,debug:true});
      process.stdin.on('data',report);await manager.ensureIdentityPublished('ab');
      process.stdout.write('UNSAFE_SDK_SAVE_RETURNED');
    })().catch(()=>{process.exitCode=1});`
  const f = await fixture(script)
  try {
    await f.wait(() => f.output().includes('\n'))
    const first = JSON.parse(f.output().split('\n')[0])
    assert.deepEqual({ fatal: first.fatal, publications: first.publications }, { fatal: true, publications: 0 })
    f.child.stdin.write('audit')
    await f.wait(() => f.output().trim().split('\n').length === 2)
    assert.equal(JSON.parse(f.output().trim().split('\n')[1]).publications, 0)
    assert.equal((await f.state())[0], 'R', 'failed save remains owned; no returned error can resume publication')
    await f.file.write('C', 1, 'utf8')
    assert.equal((await bounded(f.closed))[0], 137)
    assert.equal((await f.state())[0], 'S')
    await assert.rejects(readFile(`/proc/${first.pid}/stat`), error => error.code === 'ENOENT')
    assert.ok(!f.output().includes('UNSAFE_SDK_SAVE_RETURNED'))
    assert.ok(!f.error().includes('PRIVATE_FAULT_NOT_FOR_STDERR'))
  } finally { await f.stop() }
})
