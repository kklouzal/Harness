#!/usr/bin/env node
// The repository's validation gate: restore and build once, then every check from docs/development.md#verification
// with bounded concurrency. Each check writes its whole output to its own log; the summary lists every check with its
// exit status and duration, and the process exits non-zero if the build or any check failed or a required tool is
// missing. Nothing is skipped silently: a check left out by --only/--changed is listed as not run.
//
// Usage: node scripts/gates.mjs [--db local|kubernetes|none] [--jobs N] [--web-jobs N] [--logs DIR]
//                               [--only REGEX] [--changed [BASE]] [--backend-args "ARGS"] [--install]
//   --db          where the backend suite's PostgreSQL comes from (default local: scripts/with-local-test-postgres;
//                 kubernetes: scripts/with-kubernetes-test-postgres; none: database tests are skipped, so the
//                 summary marks the gate incomplete)
//   --jobs        checks running at once besides the backend suite and the web checks (default 2)
//   --web-jobs    concurrent web smokes inside the web check (default 2)
//   --only        run only checks whose name matches REGEX (the build always runs)
//   --changed     targeted mode for development: run only the checks the files changed since BASE (default: the
//                 merge base with master, plus uncommitted changes) can affect; when only backend test files changed,
//                 the backend suite runs just their classes. Not a release gate.
//   --backend-args extra arguments for the backend test application, e.g. "--filter-class Harness.Server.Tests.X"
//   --install     run `npm ci` first in each JavaScript package the selected checks need whose install is missing or
//                 older than its package-lock.json. Without it such a gate stops before the build and names them.
import { spawn, execFileSync } from 'node:child_process'
import fs from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

const root = fileURLToPath(new URL('../', import.meta.url))
const argv = process.argv.slice(2)
// An option's value is the next argument as given, even when it starts with "--" (--backend-args "--filter-class X").
const option = (name, fallback) => {
  const i = argv.indexOf(name)
  if (i < 0) return fallback
  if (i + 1 >= argv.length) throw new Error(`${name} needs a value`)
  return argv[i + 1]
}
// --changed takes an optional BASE: the next argument, unless it is another option.
const changedOption = (() => {
  const i = argv.indexOf('--changed')
  if (i < 0) return undefined
  const value = argv[i + 1]
  return value === undefined || value.startsWith('--') ? true : value
})()
const db = option('--db', 'local')
if (!['local', 'kubernetes', 'none'].includes(db)) throw new Error('--db must be local, kubernetes or none')
const positive = (name, fallback) => {
  const value = Number(option(name, fallback))
  if (!Number.isInteger(value) || value < 1) throw new Error(`${name} must be a positive integer`)
  return value
}
const jobs = positive('--jobs', 2)
const webJobs = positive('--web-jobs', 2)
const logs = path.resolve(String(option('--logs', fs.mkdtempSync(path.join(os.tmpdir(), 'harness-gates-')))))
fs.mkdirSync(logs, { recursive: true })
const only = option('--only') !== undefined ? new RegExp(option('--only')) : null
const backendArgs = option('--backend-args', '').split(/\s+/).filter(Boolean)

const git = (...args) => execFileSync('git', args, { cwd: root, encoding: 'utf8' }).trim()

// Targeted mode: the changed paths decide which checks can be affected.
let changed = null
if (changedOption) {
  const base = typeof changedOption === 'string' ? changedOption : git('merge-base', 'HEAD', 'master')
  changed = [...new Set([
    ...git('diff', '--name-only', base).split('\n'),
    ...git('ls-files', '--others', '--exclude-standard').split('\n')
  ].filter(Boolean))]
}
const touches = pattern => changed === null || changed.some(file => pattern.test(file))
const dotnetSources = /^(src\/Harness\.(Server|Storage\w*)\/|tests\/Harness\.Server\.Tests\/|scripts\/Harness\.PostgresSecretValidator\/|Harness\.slnx|global\.json|Directory\.)/

// Backend: when every changed .NET file is a test file, only those classes run.
const backendFilter = () => {
  if (changed === null) return []
  const dotnet = changed.filter(file => dotnetSources.test(file))
  if (dotnet.length === 0 || !dotnet.every(file => /^tests\/Harness\.Server\.Tests\/[^/]+Tests\.cs$/.test(file))) return []
  // A file's tests belong to the classes it declares (partial classes span files; groups are nested classes).
  const classes = new Set(dotnet.flatMap(file => {
    if (!fs.existsSync(path.join(root, file))) return []
    return [...fs.readFileSync(path.join(root, file), 'utf8').matchAll(/^public (?:sealed )?(?:partial )?class (\w+)/gm)].map(match => match[1])
  }))
  return [...classes].flatMap(name => ['--filter-class', `Harness.Server.Tests.${name}*`])
}

const testApp = path.join(root, 'tests/Harness.Server.Tests/bin/Debug/net10.0/Harness.Server.Tests')
const backendCommand = () => {
  const run = [testApp, ...backendFilter(), ...backendArgs]
  if (db === 'local') return ['scripts/with-local-test-postgres', ...run]
  // The cluster test database shares its PostgreSQL instance with production: a quarter of the default parallelism
  // (16 classes at once on this host), so far fewer connections than the 95 the local database peaked at.
  if (db === 'kubernetes') return ['scripts/with-kubernetes-test-postgres', ...run, '--max-threads', '4']
  return run
}

// name, command, whether it can be affected by the change set, and its weight: the backend suite and the web smokes
// each use most of the host, so they run beside each other and the light checks share the remaining slots.
const checks = [
  // installs: the npm packages a check needs installed (CloakBridgeLifecycleTests drive the real Cloak SDK).
  { name: 'backend', installs: ['src/Harness.CloakAdapter'], command: backendCommand, affected: () => touches(dotnetSources) || touches(/^src\/Harness\.CloakAdapter\//), heavy: true },
  { name: 'web', installs: ['web', 'src/Harness.BrowserRuntime'], command: () => ['node', 'scripts/run-web-checks.mjs', '--jobs', String(webJobs), '--logs', path.join(logs, 'web')], affected: () => touches(/^(web\/|scripts\/(test-|run-web-checks|[\w-]+-fixture\.mjs|generate-playwright))/), heavy: true },
  { name: 'format', command: () => ['dotnet', 'format', 'Harness.slnx', '--verify-no-changes', '--no-restore'], affected: () => touches(/\.(cs|csproj|slnx|editorconfig)$|^\.editorconfig$/) },
  { name: 'cloak-adapter', installs: ['src/Harness.CloakAdapter'], command: () => ['npm', '--prefix', 'src/Harness.CloakAdapter', 'test'], affected: () => touches(/^src\/Harness\.CloakAdapter\//) },
  { name: 'esphome-adapter', command: () => [process.env.HARNESS_ESPHOME_TEST_PYTHON || 'python3', '-m', 'unittest', 'discover', '-s', 'src/Harness.EsphomeAdapter', '-v'], affected: () => touches(/^src\/Harness\.EsphomeAdapter\//) },
  { name: 'exec-launcher', command: () => ['bash', 'scripts/test-exec-launcher'], affected: () => touches(/^(tests\/Harness\.ExecLauncher\.Tests\/|src\/Harness\.(?:ExecLauncher\/|Server\/native\/)|scripts\/test-exec-launcher)/) },
  { name: 'playwright-owner-protocol', command: () => ['node', 'scripts/generate-playwright-owner-protocol.mjs', '--check'], affected: () => touches(/playwright|BrowserRuntime|native\//i) },
  { name: 'fetch-pinned-archive', command: () => ['node', 'scripts/test-fetch-pinned-archive.mjs'], affected: () => touches(/fetch-pinned-archive/) },
  { name: 'upload-proxy', command: () => ['node', 'scripts/test-upload-proxy.mjs'], affected: () => touches(/^(deploy\/|web\/nginx|scripts\/test-upload-proxy)/) },
  { name: 'web-compression', command: () => ['node', 'scripts/test-web-compression.mjs'], affected: () => touches(/^(deploy\/|web\/nginx|scripts\/test-web-compression)/) },
  { name: 'web-proxy-key', command: () => ['node', 'scripts/test-web-proxy-key.mjs'], affected: () => touches(/^(deploy\/|web\/nginx|scripts\/test-web-proxy-key)/) },
  { name: 'companion-proxy', command: () => ['node', 'scripts/test-companion-proxy.mjs'], affected: () => touches(/^(deploy\/|web\/nginx|scripts\/test-companion-proxy)/) },
  { name: 'companion-protocol', command: () => ['node', 'scripts/generate-companion-protocol.mjs', '--check'], affected: () => touches(/^(src\/Harness\.Companion\/protocol\/|src\/Harness\.Server\/Companion|scripts\/generate-companion-protocol)/) },
  { name: 'deploy-render', command: () => ['bash', 'scripts/check-deploy-render'], affected: () => touches(/^(deploy\/kubernetes\/|deploy\/k3s\/site-overlay|scripts\/check-deploy-render)/) },
  { name: 'harness-cli', command: () => ['bash', 'scripts/test-harness-cli'], affected: () => touches(/^(deploy\/k3s\/harness$|scripts\/test-harness-cli)/) },
  { name: 'harness-windows', command: () => ['bash', 'scripts/test-harness-windows'], affected: () => touches(/^(deploy\/windows\/|scripts\/test-harness-windows)/) },
  { name: 'compose-config', command: () => ['docker', 'compose', 'config', '--quiet'], env: { HARNESS_PROXY_KEY: 'gate'.repeat(16) }, affected: () => touches(/^(compose\.yaml|deploy\/compose\/)/) },
  { name: 'diff-check', command: () => ['git', 'diff', '--check'], affected: () => true }
]

const results = []
const logFile = name => path.join(logs, `${name}.log`)
const run = (name, command, env = {}) => new Promise(resolve => {
  const started = performance.now()
  const log = fs.openSync(logFile(name), 'w')
  fs.writeSync(log, `$ ${command.join(' ')}\n`)
  const child = spawn(command[0], command.slice(1), { cwd: root, stdio: ['ignore', log, log], env: { ...process.env, ...env } })
  // A spawn failure is followed by Node's own 'close'; the check settles once, and its log is closed once.
  let settled = false
  const finish = code => {
    if (settled) return
    settled = true
    fs.closeSync(log)
    const result = { name, code: code ?? 1, seconds: (performance.now() - started) / 1000 }
    results.push(result)
    process.stdout.write(`${result.code === 0 ? 'ok  ' : 'FAIL'} ${name} (${result.seconds.toFixed(1)}s)\n`)
    resolve(result)
  }
  child.on('error', error => { if (!settled) fs.writeSync(log, `${error}\n`); finish(127) })
  child.on('close', finish)
})

const started = performance.now()
const notRun = []
const selected = checks.filter(check => {
  const chosen = (!only || only.test(check.name)) && check.affected()
  if (!chosen) notRun.push(check.name)
  return chosen
})

// An npm package is installed when `npm ci` has written node_modules/.package-lock.json since package-lock.json changed.
const installed = directory => {
  const marker = path.join(root, directory, 'node_modules', '.package-lock.json')
  return fs.existsSync(marker) && fs.statSync(marker).mtimeMs >= fs.statSync(path.join(root, directory, 'package-lock.json')).mtimeMs
}
const missing = [...new Set(selected.flatMap(check => check.installs ?? []))].filter(directory => !installed(directory))
if (missing.length && !argv.includes('--install')) {
  console.error(`Not installed or older than package-lock.json: ${missing.join(', ')}.\n`
    + `Run npm ci there (${missing.map(directory => `(cd ${directory} && npm ci)`).join('; ')}) or pass --install.`)
  process.exit(2)
}
for (const directory of missing) {
  const install = await run(`install-${directory.replace(/[^\w.-]/g, '_')}`, ['npm', 'ci', '--prefix', directory, '--no-audit', '--no-fund'])
  if (install.code !== 0) { console.log(`install failed: ${directory}`); process.exit(1) }
}

const build = await run('build', ['dotnet', 'build', 'Harness.slnx', '-p:UseSharedCompilation=false'])
if (build.code === 0) {
  const heavy = selected.filter(check => check.heavy)
  const light = selected.filter(check => !check.heavy)
  await Promise.all([
    ...heavy.map(check => run(check.name, check.command(), check.env)),
    ...Array.from({ length: Math.min(jobs, light.length) }, async () => {
      while (light.length) { const check = light.shift(); await run(check.name, check.command(), check.env) }
    })
  ])
}

const failed = results.filter(result => result.code !== 0)
console.log(`\n${results.length} run, ${failed.length} failed, ${((performance.now() - started) / 1000).toFixed(1)}s; logs in ${logs}`)
for (const result of failed) console.log(`failed: ${result.name} (exit ${result.code}) -> ${logFile(result.name)}`)
if (notRun.length) console.log(`not run (${changed ? 'not affected by the change set' : 'excluded by --only'}): ${notRun.join(', ')}`)
if (db === 'none') console.log('incomplete: --db none skips every PostgreSQL-backed backend test')
if (changed || only || notRun.length || backendArgs.length) console.log('targeted run: not a release gate')
process.exitCode = failed.length || build.code !== 0 ? 1 : 0
