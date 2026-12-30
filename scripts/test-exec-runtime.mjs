// Node24; Linux/Docker matching-image execution regression gate.
// Resource setup/retirement is shared; the original twenty assertions retain
// their independent workloads and default 512MiB/one-CPU target. Admission
// regressions additionally require rejection before any workspace preparation.
import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { chown, mkdir, readFile, readdir, writeFile } from 'node:fs/promises';
import net from 'node:net';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { withRuntimeFixture } from './runtime-test-fixture.mjs';

let stage = 'setup';
await withRuntimeFixture(async fixture => {
  const { image, name, workspace, proofs, tokenPath, token, docker, request, marker } = fixture;
let fence;
// Exec control protocol v3: commands name their root; agent roots are the
// original per-agent workspaces.
function agentRoot(agentId) {
  return { kind: 'agent', agentId, projectId: null, conversationId: null, mode: null };
}
function command(agentId, runId, source, timeoutSeconds = 5, additional = {}) {
  return { root: agentRoot(agentId), runId, executionId: randomUUID(), command: source, timeoutSeconds,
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
  stage = 'execution pressure reads the container cgroup';
  const pressure = await request('/v1/execution-pressure');
  assert.equal(pressure.status, 200);
  assert.equal(pressure.value.memoryLimitBytes, 512 * 1024 * 1024);
  assert.ok(pressure.value.memoryBytes > 0);
  assert.equal(pressure.value.memoryEpisode, 0);
  assert.ok(pressure.value.throttledPeriodsPercent >= 0 && pressure.value.throttledPeriodsPercent <= 100);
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
    waitSeconds: 0, activeSessionLimit: 1, fileFence: fence, root: agentRoot(closedAgent)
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

  stage = 'request numbers reach every registered dispatch and cleanup';
  const numbered = (route, body, number) => request(route, body, undefined, undefined, { 'X-Harness-Request-Number': number });
  settled(await numbered('/v1/execute', command(agent, randomUUID(), 'printf numbered'), `${fence.generation}/1`), 'succeeded');
  const jobLogs = `.harness/exec-jobs/${randomUUID()}/${randomUUID()}`;
  for (const [route, body] of [
    ['/v1/execute', command(agent, randomUUID(), 'touch forbidden')],
    ['/v1/execute', command(agent, undefined, 'touch forbidden', 5, { stdoutRelativePath: `${jobLogs}/stdout.log`, stderrRelativePath: `${jobLogs}/stderr.log` })],
    ['/v1/git', { root: { kind: 'project', agentId: agent, projectId: randomUUID(), conversationId: null, mode: null },
      arguments: ['init', '--bare'], environment: null, stdin: null, timeoutSeconds: 5, executionId: randomUUID(), fileFence: fence }],
    ['/v1/interactive', { action: 'start', agentId: agent, runId: randomUUID(), command: 'touch forbidden',
      waitSeconds: 0, activeSessionLimit: 1, fileFence: fence, root: agentRoot(agent) }],
    ['/v1/interactive', { action: 'close_run', agentId: agent, runId: randomUUID() }],
    ['/v1/file-executions/cancel', { fence, executionId: randomUUID() }],
    ['/v1/file-executions/move', { fence, executionId: randomUUID(), agentId: agent, runId: randomUUID(), conversationId: randomUUID(), timeoutSeconds: 60 }],
  ]) assert.equal((await numbered(route, body, 'not-a-number')).status, 400, `${route} ignored its request number`);
  await assert.rejects(readFile(path.join(workspace, agent, 'forbidden')), { code: 'ENOENT' });

  stage = 'worktree roots, sandbox policy and git runner';
  const projectId = randomUUID();
  const conversationId = randomUUID();
  const projectRoot = { kind: 'project', agentId: agent, projectId, conversationId: null, mode: null };
  const worktreeRoot = mode => ({ kind: 'worktree', agentId: agent, projectId, conversationId, mode });
  const projectPath = `/workspaces/projects/${projectId}`;
  const worktreePath = `${projectPath}/worktrees/${conversationId}`;
  const hostWorktree = path.join(workspace, 'projects', projectId, 'worktrees', conversationId);
  const identity = { GIT_AUTHOR_NAME: 'Agent', GIT_AUTHOR_EMAIL: 'agent@harness.local',
    GIT_AUTHOR_DATE: '2026-10-26T12:00:00Z', GIT_COMMITTER_NAME: 'Harness',
    GIT_COMMITTER_EMAIL: 'harness@harness.local', GIT_COMMITTER_DATE: '2026-10-26T12:00:00Z' };
  const gitRequest = (root, args, environment = null) => ({ root, arguments: args, environment, stdin: null,
    timeoutSeconds: 60, executionId: randomUUID(), fileFence: fence });
  async function git(root, args, { environment = null, expect = 'succeeded' } = {}) {
    const result = await request('/v1/git', gitRequest(root, args, environment));
    assert.equal(result.status, 200, JSON.stringify(result.value));
    const stderr = Buffer.from(result.value.stderr, 'base64').toString('utf8');
    assert.equal(result.value.status, expect, `git ${args.join(' ')}: ${stderr}`);
    assert.equal(result.value.processSettlementConfirmed, true);
    assert.deepEqual(result.value.fence, fence);
    return Buffer.from(result.value.stdout, 'base64').toString('utf8').trim();
  }
  await git(projectRoot, ['init', '--bare', '--initial-branch=main']);
  const emptyTree = await git(projectRoot, ['mktree']);
  const seed = await git(projectRoot, ['commit-tree', emptyTree, '-m', 'seed'], { environment: identity });
  await git(projectRoot, ['update-ref', 'refs/heads/main', seed]);
  await git(projectRoot, ['worktree', 'add', '-b', 'harness/fixture', worktreePath, 'main']);
  assert.equal((await request('/v1/git', gitRequest(projectRoot, ['push', 'origin']))).status, 400,
    'Network git was admitted');
  assert.equal((await request('/v1/git', gitRequest(agentRoot(agent), ['status']))).status, 400,
    'Agent-root git was admitted');
  settled(await request('/v1/execute', { ...command(agent, randomUUID(), [
    'set -e', `test "$PWD" = '${worktreePath}'`, 'test "$HOME" = "$PWD/.home"',
    `test "$npm_config_cache" = '${projectPath}/caches/npm'`, 'test "$(git rev-parse --abbrev-ref HEAD)" = harness/fixture',
    'printf built > built.txt', `touch '${projectPath}/caches/npm/entry'`,
    `if touch '${projectPath}/repo.git/config.new' 2>/dev/null; then exit 3; fi`,
    `if ls '/workspaces/${agent}' >/dev/null 2>&1; then exit 4; fi`].join('\n')), root: worktreeRoot('build') }), 'succeeded');
  assert.equal(await readFile(path.join(hostWorktree, 'built.txt'), 'utf8'), 'built');
  assert.equal(await git(worktreeRoot('build'), ['status', '--porcelain', '--', 'built.txt']), '?? built.txt');
  settled(await request('/v1/execute', { ...command(agent, randomUUID(), [
    'set -e', 'if printf x > built.txt 2>/dev/null; then exit 5; fi', 'if touch new.txt 2>/dev/null; then exit 6; fi',
    'printf plan > .harness/plans/plan.md', 'touch .tmp/t .home/h .harness/exec-output/o',
    `if touch '${projectPath}/caches/npm/plan' 2>/dev/null; then exit 7; fi`].join('\n')), root: worktreeRoot('plan') }), 'succeeded');
  assert.equal(await readFile(path.join(hostWorktree, 'built.txt'), 'utf8'), 'built');
  assert.equal(await readFile(path.join(hostWorktree, '.harness', 'plans', 'plan.md'), 'utf8'), 'plan');
  stage = 'publication staging unreachable from sandboxed commands';
  // File tools stage prepared files beside the execution root (WorkspaceFileSystem.
  // OpenPublicationStaging). These fixtures belong to the workspace user, so only the
  // sandbox can deny the command; the staged bytes must stay exactly as prepared.
  const stagedName = '0123456789abcdef0123456789abcdef.tmp';
  const stagingDirectories = [path.join(workspace, '.harness-staging'),
    path.join(workspace, 'projects', projectId, 'worktrees', '.harness-staging')];
  // The runtime already seeded the agent root's .gitignore through the first one, and left nothing behind.
  assert.deepEqual(await readdir(stagingDirectories[0]), []);
  assert.match(await readFile(path.join(workspace, agent, '.gitignore'), 'utf8'), /^# Harness-managed workspace runtime directories\n/);
  assert.deepEqual((await readdir(path.join(workspace, agent))).filter(name => /^\.harness-[0-9a-f]{32}\.tmp$/.test(name)), []);
  for (const directory of stagingDirectories) {
    await mkdir(directory, { mode: 0o700, recursive: true });
    await chown(directory, 1654, 1654);
    await writeFile(path.join(directory, stagedName), 'prepared');
    await chown(path.join(directory, stagedName), 1654, 1654);
  }
  const stagingProbe = ['/workspaces/.harness-staging', `${projectPath}/worktrees/.harness-staging`].flatMap(directory => [
    `if ls '${directory}' >/dev/null 2>&1; then exit 11; fi`,
    `if cat '${directory}/${stagedName}' >/dev/null 2>&1; then exit 12; fi`,
    `if printf substituted > '${directory}/${stagedName}' 2>/dev/null; then exit 13; fi`,
    `if rm '${directory}/${stagedName}' 2>/dev/null; then exit 14; fi`,
    `if mv '${directory}/${stagedName}' ./stolen 2>/dev/null; then exit 15; fi`,
    `if ln -s /tmp '${directory}/planted' 2>/dev/null; then exit 16; fi`,
    `if touch '${directory}/planted' 2>/dev/null; then exit 17; fi`]).join('\n');
  settled(await request('/v1/execute', command(agent, randomUUID(), stagingProbe)), 'succeeded');
  settled(await request('/v1/execute', { ...command(agent, randomUUID(), stagingProbe), root: worktreeRoot('build') }), 'succeeded');
  for (const directory of stagingDirectories) {
    assert.deepEqual(await readdir(directory), [stagedName]);
    assert.equal(await readFile(path.join(directory, stagedName), 'utf8'), 'prepared');
  }
  await git(worktreeRoot('plan'), ['commit', '--allow-empty', '-m', 'plan'], { environment: identity, expect: 'failed' });
  await git(worktreeRoot('build'), ['add', 'built.txt']);
  await git(worktreeRoot('build'), ['commit', '-m', 'Agent: built'], { environment: identity });
  assert.equal(await git(worktreeRoot('build'), ['log', '-1', '--format=%s']), 'Agent: built');
  const worktreeJob = randomUUID();
  const worktreeLogs = `.harness/exec-jobs/${conversationId}/${worktreeJob}`;
  settled(await request('/v1/execute', { ...command(agent, undefined, 'printf job-in-worktree', null,
    { executionId: worktreeJob, stdoutRelativePath: `${worktreeLogs}/stdout.log`,
      stderrRelativePath: `${worktreeLogs}/stderr.log` }), root: worktreeRoot('plan') }), 'succeeded');
  assert.equal(await readFile(path.join(hostWorktree, worktreeLogs, 'stdout.log'), 'utf8'), 'job-in-worktree');
  const planTerminalRun = randomUUID();
  const planTerminal = await request('/v1/interactive', {
    action: 'start', agentId: agent, runId: planTerminalRun, waitSeconds: 0, activeSessionLimit: 1, fileFence: fence,
    root: worktreeRoot('plan'),
    command: 'if touch pty-denied 2>/dev/null; then touch .tmp/pty-wrote; else touch .tmp/pty-refused; fi; sleep 120' });
  assert.equal(planTerminal.status, 200, JSON.stringify(planTerminal.value));
  assert.equal(planTerminal.value.status, 'running');
  for (let attempt = 0; ; attempt++) {
    try { await readFile(path.join(hostWorktree, '.tmp', 'pty-refused')); break; }
    catch (error) { if (error.code !== 'ENOENT' || attempt >= 200) throw error; }
    await new Promise(resolve => setTimeout(resolve, 25));
  }
  await assert.rejects(readFile(path.join(hostWorktree, 'pty-denied')), { code: 'ENOENT' });
  assert.equal((await close(agent, planTerminalRun)).closed, 1);

  stage = 'user project terminals: window retention under worktree build/plan policies';
  // CodingTerminalService.ShellCommand: the interactive Bash a project terminal runs.
  const userShell = 'export HARNESS_TERMINAL_ROOT="$PWD" PS1=\'${PWD/#"$HARNESS_TERMINAL_ROOT"/.} \\$ \'; ' +
    'exec /bin/bash --noprofile --norc -i';
  async function userTerminal(mode) {
    const scope = randomUUID();
    const started = await request('/v1/interactive', {
      action: 'start', agentId: agent, runId: scope, command: userShell, waitSeconds: 0, rows: 30, columns: 100,
      activeSessionLimit: 1, fileFence: fence, root: worktreeRoot(mode), retention: 'window' });
    assert.equal(started.status, 200, JSON.stringify(started.value));
    assert.equal(started.value.status, 'running');
    const listed = await request('/v1/interactive', { action: 'list', agentId: agent, runId: scope });
    assert.equal(listed.value.length, 1);
    assert.equal(listed.value[0].retention, 'window');
    const terminal = { scope, sessionId: started.value.sessionId, offset: 0, text: '' };
    terminal.type = async (text) => {
      const sent = await request('/v1/interactive', { action: 'interact', agentId: agent, runId: scope,
        sessionId: terminal.sessionId, inputHex: Buffer.from(text, 'utf8').toString('hex'), waitSeconds: 0 });
      assert.equal(sent.status, 200, JSON.stringify(sent.value));
      assert.equal(sent.value.status, 'running');
      assert.equal(sent.value.output, '', 'window control replies carry no output copy');
    };
    // Reads return as soon as output is available, so a large output is bounded by time, not reads.
    terminal.until = async (pattern, attempts = 30, seconds = 0) => {
      const deadline = Date.now() + seconds * 1000;
      for (let attempt = 0; (attempt < attempts || Date.now() < deadline) && !pattern.test(terminal.text); attempt++) {
        const read = await request('/v1/interactive', { action: 'read', agentId: agent, runId: scope,
          sessionId: terminal.sessionId, offset: terminal.offset, waitSeconds: 1 });
        assert.equal(read.status, 200, JSON.stringify(read.value));
        assert.ok(read.value.startOffset >= terminal.offset);
        terminal.text += read.value.output;
        terminal.offset = read.value.nextOffset;
      }
      assert.match(terminal.text, pattern, `terminal output ends ${JSON.stringify(terminal.text.slice(-300))}`);
    };
    return terminal;
  }
  const buildShell = await userTerminal('build');
  await buildShell.until(/\. \$ $/);
  await buildShell.type('printf user-made > user-made.txt; echo "home=$HOME term=$TERM"; cd .harness\r');
  await buildShell.until(/\.\/\.harness \$ $/);
  assert.match(buildShell.text, new RegExp(`home=${worktreePath}/\\.home term=xterm-256color`));
  assert.equal(await readFile(path.join(hostWorktree, 'user-made.txt'), 'utf8'), 'user-made');
  // More than the retained window: the shell keeps running and readers skip the dropped prefix.
  await buildShell.type("head -c 3000000 /dev/zero | tr '\\0' x; echo; echo window-done\r");
  await buildShell.until(/window-done\r\n(?:\x1b\[\?2004h)?\.\/\.harness \$ $/, 200, 120);
  const windowList = await request('/v1/interactive', { action: 'list', agentId: agent, runId: buildShell.scope });
  assert.equal(windowList.value[0].status, 'running');
  assert.ok(windowList.value[0].outputBytes > 3000000, JSON.stringify(windowList.value[0]));
  const fromStart = await request('/v1/interactive', { action: 'read', agentId: agent, runId: buildShell.scope,
    sessionId: buildShell.sessionId, offset: 0, waitSeconds: 0 });
  assert.ok(fromStart.value.startOffset > 0 && windowList.value[0].outputBytes - fromStart.value.startOffset <= 1048576,
    JSON.stringify({ startOffset: fromStart.value.startOffset, outputBytes: fromStart.value.outputBytes }));
  assert.equal((await close(agent, buildShell.scope)).closed, 1);
  const planShell = await userTerminal('plan');
  await planShell.until(/\. \$ $/);
  await planShell.type('touch plan-user.txt || echo refused-$?; touch .tmp/plan-user && echo tmp-ok\r');
  await planShell.until(/tmp-ok\r\n(?:\x1b\[\?2004h)?\. \$ $/);
  assert.match(planShell.text, /refused-1/);
  await assert.rejects(readFile(path.join(hostWorktree, 'plan-user.txt')), { code: 'ENOENT' });
  assert.equal((await close(agent, planShell.scope)).closed, 1);
  assert.equal((await request('/v1/interactive', { action: 'start', agentId: agent, runId: planShell.scope, command: userShell,
    waitSeconds: 0, activeSessionLimit: 1, fileFence: fence, root: worktreeRoot('plan'), retention: 'window' })).status, 409,
    'A closed terminal scope admitted another start');

  stage = 'interactive lifecycle and closed-scope admission';
  const interactiveRun = randomUUID();
  const interactiveStart = {
    action: 'start', agentId: agent, runId: interactiveRun,
    command: 'touch pty-started; read -r value; printf "pty:%s\\n" "$value"; sleep 120',
    waitSeconds: 0, activeSessionLimit: 1, fileFence: fence, root: agentRoot(agent)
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
  const unrelated = await request('/v1/file-executions/state');
  assert.equal(unrelated.value.occupied, 2, 'Scoped close incorrectly stopped unrelated work');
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

  stage = 'running command moved to the background';
  const move = (executionId, runId, conversationId, additional = {}) => request('/v1/file-executions/move',
    { fence, executionId, agentId: agent, runId, conversationId, timeoutSeconds: 3600, ...additional });
  // Its foreground limit of three seconds must not end it, and the end of its run must not reach it. The larger output is
  // above the limit at which a foreground command starts to keep its output in files.
  for (const [root, directory, filler] of [
    [agentRoot(agent), path.join(workspace, agent), 0],
    [agentRoot(agent), path.join(workspace, agent), 400_000],
    [worktreeRoot('plan'), hostWorktree, 400_000],
  ]) {
    const movedRun = randomUUID();
    const conversation = randomUUID();
    const scratch = `.tmp/moved-${randomUUID()}`;
    const payload = { ...command(agent, movedRun, [
      `mkdir -p ${scratch}; echo start >> ${scratch}/starts; echo $$ > ${scratch}/pid`,
      `printf before; head -c ${filler} /dev/zero | tr '\\0' a; printf warning >&2; touch ${scratch}/ready`,
      `until [ -e ${scratch}/go ]; do sleep 0.05; done`,
      `head -c ${filler} /dev/zero | tr '\\0' b; printf after; printf last >&2; exit 3`].join('\n'), 3), root };
    const moved = request('/v1/execute', payload);
    const until = async file => {
      for (let attempt = 0; ; attempt++) {
        try { return await readFile(path.join(directory, scratch, file), 'utf8'); }
        catch (error) { if (error.code !== 'ENOENT' || attempt >= 200) throw error; }
        await delay(25, undefined, { signal: fixture.overall });
      }
    };
    await until('ready');
    const pid = (await until('pid')).trim();
    for (let click = 0; click < 2; click++) {
      const answer = await move(payload.executionId, movedRun, conversation);
      assert.equal(answer.status, 200, JSON.stringify(answer.value));
      assert.equal(answer.value.outcome, 'moved', JSON.stringify(answer.value));
      assert.deepEqual([answer.value.executionId, answer.value.fence], [payload.executionId, fence]);
    }
    assert.equal((await close(agent, movedRun)).foregroundClosed, 0, 'A closed run still owned the command that moved');
    await delay(3_500, undefined, { signal: fixture.overall });
    assert.equal((await request('/v1/file-executions/state')).value.occupied, 1, 'The moved command ended with its foreground limit');
    assert.equal(await until('pid'), `${pid}\n`);
    await writeFile(path.join(directory, scratch, 'go'), '');
    const ended = await moved;
    settled(ended, 'failed');
    assert.equal(ended.value.exitCode, 3);
    const logs = path.join(directory, '.harness', 'exec-jobs', conversation, payload.executionId);
    assert.equal(await readFile(path.join(logs, 'stdout.log'), 'utf8'), `before${'a'.repeat(filler)}${'b'.repeat(filler)}after`);
    assert.equal(await readFile(path.join(logs, 'stderr.log'), 'utf8'), 'warninglast');
    assert.equal(await until('starts'), 'start\n', 'The command was started again');
    assert.equal((await move(payload.executionId, movedRun, conversation)).value.outcome, 'moved', 'The answer changed after the end');
  }
  const cancelledRun = randomUUID();
  const cancelledPayload = command(agent, cancelledRun, 'touch moved-started; sleep 120', 120);
  const cancelledMove = request('/v1/execute', cancelledPayload);
  await marker(agent, 'moved-started');
  assert.equal((await move(cancelledPayload.executionId, randomUUID(), randomUUID())).value.outcome, 'not_running',
    'Another run moved the command');
  assert.equal((await move(cancelledPayload.executionId, cancelledRun, randomUUID(), { timeoutSeconds: 0 })).status, 400);
  assert.equal((await move(cancelledPayload.executionId, cancelledRun, randomUUID(), { fence: { ...fence, generation: fence.generation - 1 } })).status, 409);
  assert.equal((await move(cancelledPayload.executionId, cancelledRun, randomUUID())).value.outcome, 'moved');
  assert.equal((await request('/v1/file-executions/cancel', { fence, executionId: cancelledPayload.executionId })).value.settlementConfirmed, true);
  settled(await cancelledMove, 'cancelled');
  const stoppedRun = randomUUID();
  const stoppedPayload = command(agent, stoppedRun, 'touch stopped-started; sleep 120', 120);
  const stopped = request('/v1/execute', stoppedPayload);
  await marker(agent, 'stopped-started');
  assert.equal((await close(agent, stoppedRun)).foregroundClosed, 1);
  assert.equal((await move(stoppedPayload.executionId, stoppedRun, randomUUID())).value.outcome, 'not_running');
  settled(await stopped, 'cancelled');
  assert.equal((await request('/v1/file-executions/state')).value.occupied, 0);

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
  const damagedState = await request('/v1/file-executions/state');
  assert.ok(damagedState.value.occupied >= 1, 'Unconfirmed settlement released its registry slot');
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
  // TCP relay (docs/design/ssh-implementation.md section 2): the real execution runtime, in this hardened container, dials
  // from its own network and pumps bytes after 101. A server that speaks first (as SSH does) is relayed intact.
  stage = 'tcp-relay';
  const { control, overall } = fixture;
  function relay(query) {
    return new Promise((resolve, reject) => {
      const socket = net.createConnection(path.join(control, 'runtime.sock'));
      let received = Buffer.alloc(0);
      const timer = setTimeout(() => { socket.destroy(); reject(new Error('relay timed out')); }, 15_000);
      socket.on('error', error => { clearTimeout(timer); reject(error); });
      socket.on('data', chunk => {
        received = Buffer.concat([received, chunk]);
        const text = received.toString('latin1');
        const end = text.indexOf('\r\n\r\n');
        if (end < 0) return;
        const head = text.slice(0, end);
        if (!head.startsWith('HTTP/1.1 101')) {
          const length = Number(/content-length: *(\d+)/i.exec(head)?.[1] ?? 0);
          if (received.length < end + 4 + length) return;
          clearTimeout(timer);
          socket.destroy();
          resolve({ status: Number(head.split(' ')[1]), body: JSON.parse(text.slice(end + 4, end + 4 + length)) });
          return;
        }
        const rest = text.slice(end + 4);
        if (!rest.includes('banner\n')) return;
        if (!rest.includes('ping')) { socket.write('ping'); return; }
        clearTimeout(timer);
        socket.destroy();
        resolve({ status: 101, relayed: rest });
      });
      socket.write(`GET /v1/tcp-relay?${query} HTTP/1.1\r\nHost: harness-exec-runtime\r\nAuthorization: Bearer ${token}\r\n` +
        'Connection: Upgrade\r\nUpgrade: harness-tcp-relay\r\n\r\n');
    });
  }
  await docker(['exec', '--detach', name, 'python3', '-c',
    "import socket\ns=socket.socket()\ns.bind(('127.0.0.1',40001))\ns.listen(1)\nc,_=s.accept()\nc.sendall(b'banner\\n')\nc.sendall(c.recv(64))\nc.close()"]);
  let relayed;
  for (let attempt = 0; attempt < 100; attempt++) {
    relayed = await relay('host=127.0.0.1&port=40001&connectTimeoutMs=2000');
    if (relayed.status === 101) break;
    await delay(50, undefined, { signal: overall });
  }
  assert.equal(relayed.status, 101, JSON.stringify(relayed));
  assert.equal(relayed.relayed, 'banner\nping');
  const refused = await relay('host=127.0.0.1&port=40002&connectTimeoutMs=2000');
  assert.equal(refused.status, 502);
  assert.equal(refused.body.code, 'refused');
  const invalid = await relay('host=bad%20host&port=22&connectTimeoutMs=2000');
  assert.equal(invalid.status, 400);
  assert.equal(invalid.body.code, 'invalid_target');

  console.log(JSON.stringify({ image, imageId: await docker(['image', 'inspect', image, '--format', '{{.Id}}']),
    passed: ['prior-proof-cache-only-reclamation', 'closed-scope-no-workspace-effects', 'stale-foreground-no-workspace-effects',
      'stale-background-no-workspace-effects', 'missing-terminal-no-workspace-effects',
      'pid1-owner-descriptor-protection', 'workspace-child-dumpability', 'normal', 'exit-failure', 'timeout',
      'worktree-build-policy', 'worktree-plan-policy', 'publication-staging-unreachable', 'worktree-background-logs', 'worktree-plan-terminal',
      'user-terminal-build-window-retention', 'user-terminal-plan-read-only', 'user-terminal-closed-scope',
      'git-project-setup', 'git-worktree-commit', 'git-plan-read-only', 'git-subcommand-and-root-admission', 'scoped-close', 'unrelated-foreground', 'detached-background',
      'interactive-start-authority', 'interactive-pty-lifecycle', 'interactive-closed-scope-late-arrival',
      'interactive-startup-recovery-cutover', 'interactive-generation-fence',
      'request-number-admission', 'duplicate-no-replay', 'closed-scope-late-arrival', 'disconnect-join',
      'move-to-background-agent-root', 'move-to-background-large-output', 'move-to-background-plan-worktree', 'move-to-background-cancel', 'move-to-background-after-close', 'forced-supervisor-death-quarantine',
      'background-forced-supervisor-death-quarantine', 'failed-recovery-remains-closed', 'tcp-relay'] }));

}, { stage: () => stage });
