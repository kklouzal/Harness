// Node24; Linux/Docker matching-image execution regression gate.
// Resource setup/retirement is shared; the original twenty assertions retain
// their independent workloads and default 512MiB/one-CPU target. Admission
// regressions additionally require rejection before any workspace preparation.
import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { readFile, readdir } from 'node:fs/promises';
import path from 'node:path';
import { withRuntimeFixture } from './runtime-test-fixture.mjs';

let stage = 'setup';
await withRuntimeFixture(async fixture => {
  const { image, name, workspace, proofs, tokenPath, token, docker, request, marker } = fixture;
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


  assert.deepEqual(await readdir(proofs), [], 'Prior-lifetime proof cache was not reclaimed before admission');
  assert.equal(await readFile(tokenPath, 'utf8'), token, 'Startup touched non-cache control state');
  const state = (await request('/v1/file-executions/state')).value;
  const reset = await request('/v1/file-executions/reset', { fence: state.fence });
  assert.equal(reset.value.settlementConfirmed, true);
  fence = reset.value.fence;
  stage = 'rejected admission has no filesystem effects';
  const closedAgent = randomUUID();
  const closedRun = randomUUID();
  await close(closedAgent, closedRun);
  assert.equal((await request('/v1/execute', command(closedAgent, closedRun, 'touch forbidden'))).status, 409);
  assert.equal((await request('/v1/interactive', {
    action: 'start', agentId: closedAgent, runId: closedRun, command: 'touch forbidden',
    waitSeconds: 0, activeSessionLimit: 1, fileFence: fence
  })).status, 409);
  await assert.rejects(readdir(path.join(workspace, closedAgent)), { code: 'ENOENT' },
    'A closed run prepared its workspace before rejecting foreground/PTY work');
  const staleFence = { ...fence, generation: fence.generation - 1 };
  for (const background of [false, true]) {
    const rejectedAgent = randomUUID();
    const executionId = randomUUID();
    const logDirectory = `.harness/exec-jobs/${randomUUID()}/${executionId}`;
    const result = await request('/v1/execute', command(rejectedAgent, randomUUID(), 'touch forbidden', 5, {
      executionId, fileFence: staleFence,
      ...(background ? { stdoutRelativePath: `${logDirectory}/stdout.log`, stderrRelativePath: `${logDirectory}/stderr.log` } : {})
    }));
    assert.equal(result.status, 409, JSON.stringify(result.value));
    await assert.rejects(readdir(path.join(workspace, rejectedAgent)), { code: 'ENOENT' },
      'An old-generation request prepared its workspace before runtime admission');
  }
  const absentAgent = randomUUID();
  const absentTerminal = await request('/v1/interactive', {
    action: 'close', agentId: absentAgent, runId: randomUUID(), sessionId: randomUUID()
  });
  assert.equal(absentTerminal.status, 200);
  assert.equal(absentTerminal.value.status, 'execution_failed');
  await assert.rejects(readdir(path.join(workspace, absentAgent)), { code: 'ENOENT' },
    'Resolving a missing existing terminal unnecessarily created a workspace');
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
  fixture.liveRequest.destroy(new Error('Intentional owned fixture disconnect'));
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
    passed: ['prior-proof-cache-only-reclamation', 'closed-scope-no-workspace-effects', 'stale-foreground-no-workspace-effects',
      'stale-background-no-workspace-effects', 'missing-terminal-no-workspace-effects',
      'pid1-owner-descriptor-protection', 'workspace-child-dumpability', 'normal', 'exit-failure', 'timeout', 'scoped-close', 'unrelated-foreground', 'detached-background',
      'interactive-start-authority', 'interactive-pty-lifecycle', 'interactive-closed-scope-late-arrival',
      'interactive-startup-recovery-cutover', 'interactive-generation-fence',
      'duplicate-no-replay', 'closed-scope-late-arrival', 'disconnect-join', 'forced-supervisor-death-quarantine',
      'background-forced-supervisor-death-quarantine', 'failed-recovery-remains-closed'] }));

}, { stage: () => stage });
