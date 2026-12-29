// Node24; repository-root cwd. Requires Linux, Docker permission and a locally
// built matching exec-runtime image explicitly selected below. Never mounts an
// existing workspace/control volume, contacts a provider, or changes Kubernetes.
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { randomBytes, randomUUID } from 'node:crypto';
import { chmod, chown, mkdir, mkdtemp, readFile, readdir, rm, writeFile } from 'node:fs/promises';
import http from 'node:http';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';

// Exit status is data for the owned CLI producer (200/201 are receipts).
// Retain bounded prefixes while draining every output byte independently.
export async function runDockerExit(args, { timeout = 30_000, stdoutLimit = 32_768, stderrLimit = 4_096 } = {}) {
  return await new Promise((resolve, reject) => {
    const child = spawn('docker', ['--host', 'unix:///var/run/docker.sock', ...args], { stdio: ['ignore', 'pipe', 'pipe'] });
    const stdout = Buffer.alloc(stdoutLimit);
    const stderr = Buffer.alloc(stderrLimit);
    let outLength = 0, errLength = 0, stdoutBytes = 0, stderrBytes = 0;
    let failure;
    const timer = setTimeout(() => { failure = new Error('Owned Docker CLI command exceeded its deadline'); child.kill('SIGKILL'); }, timeout);
    child.stdout.on('data', chunk => {
      if (chunk.length > Number.MAX_SAFE_INTEGER - stdoutBytes) {
        failure = new Error('Owned stdout byte accounting exhausted'); child.kill('SIGKILL'); return;
      }
      stdoutBytes += chunk.length;
      const keep = Math.min(chunk.length, stdout.length - outLength);
      chunk.copy(stdout, outLength, 0, keep); outLength += keep;
    });
    child.stderr.on('data', chunk => {
      if (chunk.length > Number.MAX_SAFE_INTEGER - stderrBytes) {
        failure = new Error('Owned stderr byte accounting exhausted'); child.kill('SIGKILL'); return;
      }
      stderrBytes += chunk.length;
      const keep = Math.min(chunk.length, stderr.length - errLength);
      chunk.copy(stderr, errLength, 0, keep); errLength += keep;
    });
    child.once('error', error => { clearTimeout(timer); reject(error); });
    child.once('close', exitCode => {
      clearTimeout(timer);
      if (failure) reject(failure);
      else resolve({ exitCode, stdout: stdout.subarray(0, outLength), stderr: stderr.subarray(0, errLength), stdoutBytes, stderrBytes });
    });
  });
}

export async function withRuntimeFixture(body, options = {}) {
assert.equal(process.platform, 'linux', 'Native runtime test requires Linux');
const image = options.image ?? process.env.HARNESS_TEST_EXEC_IMAGE;
assert.ok(image && /^[a-zA-Z0-9][a-zA-Z0-9._/:@-]{0,255}$/.test(image),
  'Set HARNESS_TEST_EXEC_IMAGE to a matching, locally built test image');
const temporary = await mkdtemp(path.join(tmpdir(), 'harness-exec-runtime-'));
await chmod(temporary, 0o700);
const control = path.join(temporary, 'control');
const workspace = path.join(temporary, 'workspaces');
const name = `harness-exec-audit-${randomUUID()}`;
const token = randomBytes(32).toString('hex');
const uid = 1654; // Declared .NET image APP_UID; checked against the image below.
let started = false;
let primaryFailure;
let liveRequest;
const outstanding = new Set();
const overall = AbortSignal.timeout(options.deadlineMs ?? 180_000);

async function docker(args, timeout = 30_000) {
  return await new Promise((resolve, reject) => {
    const child = spawn('docker', ['--host', 'unix:///var/run/docker.sock', ...args], { stdio: ['ignore', 'pipe', 'pipe'] });
    let output = '';
    let failure = '';
    const timer = setTimeout(() => { failure = 'Docker command exceeded deadline'; child.kill('SIGKILL'); }, timeout);
    child.stdout.on('data', chunk => { output += chunk; if (output.length > 262_144) { failure = 'Docker output exceeded bound'; child.kill('SIGKILL'); } });
    child.stderr.on('data', chunk => { failure = (failure + chunk).slice(-65_536); });
    child.once('error', error => { clearTimeout(timer); reject(error); });
    child.once('close', code => { clearTimeout(timer); code === 0 ? resolve(output.trim()) : reject(new Error(`Docker fixture failed (${code}): ${failure}`)); });
  });
}

function request(route, body, selectedTimeout = 30_000, expose = false, headers = {}) {
  const operation = new Promise((resolve, reject) => {
    const wire = body === undefined ? undefined : JSON.stringify(body);
    const call = http.request({ socketPath: path.join(control, 'runtime.sock'), path: route,
      method: wire === undefined ? 'GET' : 'POST',
      headers: { ...headers, Authorization: `Bearer ${token}`, ...(wire === undefined ? {} : {
        'Content-Type': 'application/json', 'Content-Length': Buffer.byteLength(wire) }) },
      signal: AbortSignal.any([overall, AbortSignal.timeout(selectedTimeout)]) }, async response => {
      try {
        const chunks = [];
        let count = 0;
        for await (const chunk of response) {
          count += chunk.length;
          assert.ok(count <= 1_048_576, 'Runtime response exceeded wire bound');
          chunks.push(chunk);
        }
        const text = Buffer.concat(chunks).toString('utf8');
        resolve({ status: response.statusCode, value: text ? JSON.parse(text) : null });
      } catch (error) { reject(error); }
    });
    call.once('error', error => reject(new Error(`${route}: ${error.message}`, { cause: error })));
    if (expose) liveRequest = call;
    call.end(wire);
  });
  outstanding.add(operation);
  // Install a rejection observer immediately, including intentionally disconnected
  // requests; the original promise still exposes its result to every assertion.
  operation.then(() => outstanding.delete(operation), () => outstanding.delete(operation));
  return operation;
}

async function marker(agent, file) {
  const target = path.join(workspace, agent, file);
  for (let attempt = 0; attempt < 200; attempt++) {
    try { return await readFile(target, 'utf8'); }
    catch (error) { if (error.code !== 'ENOENT') throw error; }
    await delay(25, undefined, { signal: overall });
  }
  throw new Error(`Owned fixture marker did not appear: ${file}`);
}

try {
  const configuration = JSON.parse(await docker(['image', 'inspect', image, '--format', '{{json .Config}}']));
  assert.equal(configuration.User, String(uid), 'Image user differs from the supported fixture target');
  assert.deepEqual(configuration.Entrypoint, ['dotnet', 'Harness.Server.dll', '--harness-exec-runtime'],
    'Image does not declare the native runtime PID1 entry point');
  await mkdir(control, { mode: 0o700 });
  await mkdir(workspace, { mode: 0o700 });
  await chown(control, uid, uid);
  await chown(workspace, uid, uid);
  const tokenPath = path.join(control, 'token');
  await writeFile(tokenPath, token, { mode: 0o600 });
  await chown(tokenPath, uid, uid);
  const proofs = path.join(control, 'process-proofs');
  await mkdir(proofs, { mode: 0o700 });
  await chown(proofs, uid, uid);
  for (const bytes of [Buffer.alloc(0), Buffer.from([0]), Buffer.from([1])]) {
    const stale = path.join(proofs, randomUUID().replaceAll('-', ''));
    await writeFile(stale, bytes, { mode: 0o600 });
    await chown(stale, uid, uid);
  }
  started = true; // A lost CLI acknowledgement still requires exact-name reconciliation.
  const bindings = [];
  assert.ok((options.bindings?.length ?? 0) <= 8, 'Owned fixture input binding count exceeds its bound');
  for (const binding of options.bindings ?? []) {
    assert.ok(path.isAbsolute(binding.source) && path.isAbsolute(binding.target)
      && !binding.source.includes(',') && !binding.target.includes(','), 'Fixture bind paths must be absolute Docker mount paths');
    bindings.push('--mount', `type=bind,source=${binding.source},target=${binding.target},readonly`);
  }
  await docker(['run', '--detach', '--name', name, '--pull', 'never', '--read-only', '--network', 'none',
    '--cap-drop', 'ALL', '--security-opt', 'no-new-privileges', '--pids-limit', '512',
    '--memory', options.memory ?? '512m', '--cpus', options.cpus ?? '1', '--tmpfs', '/tmp:rw,size=67108864,mode=1777',
    '--mount', `type=bind,source=${control},target=/run/harness-exec`,
    '--mount', `type=bind,source=${workspace},target=/workspaces`, ...bindings, image]);
  let ready = false;
  for (let attempt = 0; attempt < 200; attempt++) {
    try { ready = (await request('/health/live', undefined, 1000)).status === 200; }
    catch (error) { if (overall.aborted) throw error; }
    if (ready) break;
    await delay(25, undefined, { signal: overall });
  }
  assert.ok(ready, 'Owned exec container did not become ready');

  await body({ image, name, control, workspace, token, uid, proofs, tokenPath,
    overall, docker, request, marker,
    get liveRequest() { return liveRequest; }
  });
} catch (error) {
  console.error(`Owned native fixture failed during ${options.stage?.() ?? 'setup'}`);
  if (started) {
    try { console.error(await docker(['logs', '--tail', '100', name])); }
    catch (diagnosticFailure) { console.error(`Fixture log capture failed: ${diagnosticFailure.message}`); }
  }
  primaryFailure = error;
} finally {
  const failures = primaryFailure ? [primaryFailure] : [];
  let containerSettled = !started;
  if (started) {
    try {
      await docker(['rm', '--force', name]); // Exact generated, owned test container only.
      containerSettled = true;
    } catch (failure) {
      failures.push(new Error(`Owned native fixture container settlement is unconfirmed: ${name}; retained mounts: ${temporary}`, { cause: failure }));
    }
  }
  // Always join admitted observers. Expected disconnected calls were already
  // asserted/joined before leaving the body. Unknown container lifetime retains
  // its private mounts rather than unlinking resources underneath a live owner.
  for (const result of await Promise.allSettled([...outstanding]))
    if (result.status === 'rejected' && !failures.includes(result.reason)) failures.push(result.reason);
  if (containerSettled) {
    try { await rm(temporary, { recursive: true, force: false }); }
    catch (failure) { failures.push(failure); }
  }
  if (failures.length) throw new AggregateError(failures, 'Native runtime verification or owned cleanup failed');
}

}
