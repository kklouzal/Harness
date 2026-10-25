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

assert.equal(process.platform, 'linux', 'Native runtime test requires Linux');
const image = process.env.HARNESS_TEST_EXEC_IMAGE;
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
let stage = 'setup';
let liveRequest;
const outstanding = new Set();
const overall = AbortSignal.timeout(180_000);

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

function request(route, body, selectedTimeout = 30_000, expose = false) {
  const operation = new Promise((resolve, reject) => {
    const wire = body === undefined ? undefined : JSON.stringify(body);
    const call = http.request({ socketPath: path.join(control, 'runtime.sock'), path: route,
      method: wire === undefined ? 'GET' : 'POST',
      headers: { Authorization: `Bearer ${token}`, ...(wire === undefined ? {} : {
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

let fence;
function command(agentId, runId, source, timeoutSeconds = 5, additional = {}) {
  return { agentId, runId, executionId: randomUUID(), command: source, timeoutSeconds,
    fileFence: fence, ...additional };
}
async function close(agentId, runId) {
  const receipt = await request('/v1/interactive', { action: 'close_run', agentId, runId });
  assert.equal(receipt.status, 200);
  assert.equal(receipt.value.foregroundSettlementConfirmed, true);
  return receipt.value;
}
function settled(result, status) {
  assert.equal(result.status, 200);
  assert.equal(result.value.status, status);
  assert.equal(result.value.processSettlementConfirmed, true);
  assert.deepEqual(result.value.fence, fence);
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
  await docker(['run', '--detach', '--name', name, '--pull', 'never', '--read-only', '--network', 'none',
    '--cap-drop', 'ALL', '--security-opt', 'no-new-privileges', '--pids-limit', '512',
    '--memory', '512m', '--cpus', '1', '--tmpfs', '/tmp:rw,size=67108864,mode=1777',
    '--mount', `type=bind,source=${control},target=/run/harness-exec`,
    '--mount', `type=bind,source=${workspace},target=/workspaces`, image]);
  let ready = false;
  for (let attempt = 0; attempt < 200; attempt++) {
    try { ready = (await request('/health/live', undefined, 1000)).status === 200; }
    catch (error) { if (overall.aborted) throw error; }
    if (ready) break;
    await delay(25, undefined, { signal: overall });
  }
  assert.ok(ready, 'Owned exec container did not become ready');
  assert.deepEqual(await readdir(proofs), [], 'Prior-lifetime proof cache was not reclaimed before admission');
  assert.equal(await readFile(tokenPath, 'utf8'), token, 'Startup touched non-cache control state');
  const state = (await request('/v1/file-executions/state')).value;
  const reset = await request('/v1/file-executions/reset', { fence: state.fence });
  assert.equal(reset.value.settlementConfirmed, true);
  fence = reset.value.fence;
  const agent = randomUUID();
  stage = 'PID1 owner descriptor boundary';
  const ownerGuard = await request('/v1/execute', command(agent, randomUUID(),
    `python3 -c 'import os,sys\ntry: os.listdir("/proc/1/fd")\nexcept PermissionError: sys.exit(0)\nsys.exit(91)'`));
  assert.equal(ownerGuard.value.exitCode, 0, 'Same-UID command could enumerate PID1 owner descriptors (91), or the boundary fixture failed');
  settled(ownerGuard, 'succeeded');
  settled(await request('/v1/execute', command(agent, randomUUID(),
    `python3 -c 'import ctypes,sys\np=ctypes.CDLL(None).prctl\nsys.exit(0 if p(3,ctypes.c_ulong(0),ctypes.c_ulong(0),ctypes.c_ulong(0),ctypes.c_ulong(0))==1 else 92)'`)), 'succeeded');
  stage = 'normal/failed/timeout';
  settled(await request('/v1/execute', command(agent, randomUUID(), 'printf native-ok')), 'succeeded');
  settled(await request('/v1/execute', command(agent, randomUUID(), 'exit 7')), 'failed');
  settled(await request('/v1/execute', command(agent, randomUUID(), 'sleep 120', 1)), 'timed_out');

  stage = 'interactive lifecycle and closed-scope admission';
  const interactiveRun = randomUUID();
  const interactiveStart = {
    action: 'start', agentId: agent, runId: interactiveRun,
    command: 'touch pty-started; read -r value; printf "pty:%s\\n" "$value"; sleep 120',
    waitSeconds: 0, activeSessionLimit: 1, fileFence: fence
  };
  assert.equal((await request('/v1/interactive', { ...interactiveStart, fileFence: null })).status, 400,
    'Interactive start without runtime authority was admitted');
  const terminal = await request('/v1/interactive', interactiveStart);
  assert.equal(terminal.status, 200);
  assert.equal(terminal.value.status, 'running');
  assert.match(terminal.value.sessionId, /^[0-9a-f-]{36}$/);
  await marker(agent, 'pty-started');
  const interacted = await request('/v1/interactive', {
    action: 'interact', agentId: agent, runId: interactiveRun,
    sessionId: terminal.value.sessionId, input: 'hello', waitSeconds: 1
  });
  assert.equal(interacted.status, 200);
  let interactiveOutput = interacted.value.output;
  let interactiveOffset = interacted.value.nextOffset;
  for (let attempt = 0; attempt < 5 && !/pty:hello/.test(interactiveOutput); attempt++) {
    const output = await request('/v1/interactive', {
      action: 'read', agentId: agent, runId: interactiveRun,
      sessionId: terminal.value.sessionId, offset: interactiveOffset, waitSeconds: 1
    });
    assert.equal(output.status, 200);
    interactiveOutput += output.value.output;
    interactiveOffset = output.value.nextOffset;
  }
  assert.match(interactiveOutput, /pty:hello/);
  assert.equal((await close(agent, interactiveRun)).closed, 1);
  assert.deepEqual((await request('/v1/interactive', {
    action: 'list', agentId: agent, runId: interactiveRun
  })).value, []);
  assert.equal((await request('/v1/interactive', interactiveStart)).status, 409,
    'Closed run admitted a delayed interactive start');

  stage = 'interactive startup recovery cutover';
  // Reproduce independent worker ordering: the first close-all sees no PTY;
  // an old request then starts before file recovery advances its generation.
  assert.equal((await request('/v1/interactive', {
    action: 'close_all', agentId: agent, runId: randomUUID()
  })).status, 200);
  const cutoverRun = randomUUID();
  const oldInteractiveStart = { ...interactiveStart, runId: cutoverRun,
    command: 'touch cutover-started; sleep 120' };
  const cutoverTerminal = await request('/v1/interactive', oldInteractiveStart);
  assert.equal(cutoverTerminal.status, 200);
  assert.equal(cutoverTerminal.value.status, 'running');
  await marker(agent, 'cutover-started');
  const cutover = await request('/v1/file-executions/reset', { fence });
  assert.equal(cutover.status, 200);
  assert.equal(cutover.value.settlementConfirmed, true);
  fence = cutover.value.fence;
  assert.deepEqual((await request('/v1/interactive', {
    action: 'list', agentId: agent, runId: cutoverRun
  })).value, [], 'Recovered generation was published while an old PTY remained owned');
  assert.equal((await request('/v1/interactive', oldInteractiveStart)).status, 409,
    'Old-generation interactive start was accepted after recovery');
  const currentRun = randomUUID();
  const currentTerminal = await request('/v1/interactive', {
    ...oldInteractiveStart, runId: currentRun, command: 'sleep 120', fileFence: fence
  });
  assert.equal(currentTerminal.status, 200);
  assert.equal(currentTerminal.value.status, 'running');
  assert.equal((await close(agent, currentRun)).closed, 1);

  const run = randomUUID();
  stage = 'scope isolation/background';
  const otherRun = randomUUID();
  const ownedPayload = command(agent, run, 'touch owned-started; sleep 120', 120);
  const otherPayload = command(agent, otherRun, 'touch other-started; sleep 120', 120);
  const backgroundId = randomUUID();
  const outputDirectory = `.harness/exec-jobs/${randomUUID()}/${backgroundId}`;
  const backgroundPayload = command(agent, undefined, 'touch background-started; sleep 120', null,
    { executionId: backgroundId, stdoutRelativePath: `${outputDirectory}/stdout.log`,
      stderrRelativePath: `${outputDirectory}/stderr.log` });
  const owned = request('/v1/execute', ownedPayload);
  const other = request('/v1/execute', otherPayload);
  const background = request('/v1/execute', backgroundPayload);
  await Promise.all(['owned-started', 'other-started', 'background-started'].map(file => marker(agent, file)));
  assert.equal((await close(agent, run)).foregroundClosed, 1);
  settled(await owned, 'cancelled');
  for (const payload of [otherPayload, backgroundPayload]) {
    const query = await request('/v1/file-executions/query', { fence, executionId: payload.executionId });
    assert.equal(query.value.settlementConfirmed, false, 'Scoped close incorrectly stopped unrelated work');
  }
  assert.equal((await request('/v1/execute', ownedPayload)).status, 409, 'Duplicate command was accepted');
  assert.equal((await request('/v1/execute', command(agent, run, 'touch must-never-run'))).status, 409,
    'Closed run admitted a delayed command');
  await assert.rejects(readFile(path.join(workspace, agent, 'must-never-run')), { code: 'ENOENT' });
  await close(agent, otherRun);
  settled(await other, 'cancelled');
  const backgroundCancel = await request('/v1/file-executions/cancel', { fence, executionId: backgroundPayload.executionId });
  assert.equal(backgroundCancel.value.settlementConfirmed, true);
  settled(await background, 'cancelled');

  const disconnectedRun = randomUUID();
  stage = 'disconnect';
  const disconnected = request('/v1/execute', command(agent, disconnectedRun,
    'touch disconnected-started; sleep 120', 120), 30_000, true);
  await marker(agent, 'disconnected-started');
  liveRequest.destroy(new Error('Intentional owned fixture disconnect'));
  await assert.rejects(disconnected, /Intentional owned fixture disconnect/);
  assert.equal((await close(agent, disconnectedRun)).foregroundClosed, 1);

  // Kill only the supervisor named by this isolated fixture command. Its child
  // has a different session/group. Neither TERM/KILL nor closed stdout is proof.
  const damagedRun = randomUUID();
  stage = 'forced supervisor death';
  const damagedPayload = command(agent, damagedRun,
    'printf "%s" "$PPID" > supervisor.pid; sleep 120', 120);
  const damaged = request('/v1/execute', damagedPayload, 45_000);
  const supervisor = (await marker(agent, 'supervisor.pid')).trim();
  assert.match(supervisor, /^[1-9][0-9]{0,8}$/);
  assert.notEqual(supervisor, '1');
  await docker(['exec', name, '/bin/kill', '-KILL', supervisor]);
  const uncertain = await damaged;
  assert.equal(uncertain.status, 200);
  assert.equal(uncertain.value.processSettlementConfirmed, false,
    'Supervisor death was mistaken for physical child settlement');
  const rejectedClose = await request('/v1/interactive', { action: 'close_run', agentId: agent, runId: damagedRun });
  assert.notEqual(rejectedClose.status, 200, 'Unconfirmed cleanup returned a success receipt');
  const query = await request('/v1/file-executions/query', { fence, executionId: damagedPayload.executionId });
  assert.equal(query.value.settlementConfirmed, false);
  assert.equal((await request('/v1/execute', damagedPayload)).status, 409);
  stage = 'forced background supervisor death';
  const damagedBackgroundId = randomUUID();
  const damagedDirectory = `.harness/exec-jobs/${randomUUID()}/${damagedBackgroundId}`;
  const damagedBackgroundPayload = command(agent, undefined,
    'printf "%s" "$PPID" > background-supervisor.pid; sleep 120', null,
    { executionId: damagedBackgroundId, stdoutRelativePath: `${damagedDirectory}/stdout.log`,
      stderrRelativePath: `${damagedDirectory}/stderr.log` });
  const damagedBackground = request('/v1/execute', damagedBackgroundPayload);
  const backgroundSupervisor = (await marker(agent, 'background-supervisor.pid')).trim();
  assert.match(backgroundSupervisor, /^[1-9][0-9]{0,8}$/);
  assert.notEqual(backgroundSupervisor, '1');
  await docker(['exec', name, '/bin/kill', '-KILL', backgroundSupervisor]);
  const backgroundUnknown = await damagedBackground;
  assert.equal(backgroundUnknown.status, 200);
  assert.equal(backgroundUnknown.value.status, 'execution_failed');
  assert.equal(backgroundUnknown.value.processSettlementConfirmed, false);
  assert.equal(backgroundUnknown.value.outputDrainConfirmed, false);
  const rejectedCancel = await request('/v1/file-executions/cancel', { fence, executionId: damagedBackgroundId });
  assert.equal(rejectedCancel.value.settlementConfirmed, false);
  assert.equal((await request('/v1/execute', damagedBackgroundPayload)).status, 409);
  const final = (await request('/v1/file-executions/state')).value;
  assert.equal(final.occupied, 2, 'Unconfirmed owned children lost their execution leases');
  const failedReset = await request('/v1/file-executions/reset', { fence });
  assert.equal(failedReset.value.settlementConfirmed, false);
  const closedState = (await request('/v1/file-executions/state')).value;
  assert.equal(closedState.resetting, true);
  assert.equal((await request('/v1/execute', command(agent, randomUUID(), 'touch never-during-recovery', 5,
    { fileFence: closedState.fence }))).status, 409);
  console.log(JSON.stringify({ image, imageId: await docker(['image', 'inspect', image, '--format', '{{.Id}}']),
    passed: ['prior-proof-cache-only-reclamation', 'pid1-owner-descriptor-protection', 'workspace-child-dumpability', 'normal', 'exit-failure', 'timeout', 'scoped-close', 'unrelated-foreground', 'detached-background',
      'interactive-start-authority', 'interactive-pty-lifecycle', 'interactive-closed-scope-late-arrival',
      'interactive-startup-recovery-cutover', 'interactive-generation-fence',
      'duplicate-no-replay', 'closed-scope-late-arrival', 'disconnect-join', 'forced-supervisor-death-quarantine',
      'background-forced-supervisor-death-quarantine', 'failed-recovery-remains-closed'] }));
} catch (error) {
  console.error(`Owned native fixture failed during ${stage}`);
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
