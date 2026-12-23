// Managed v2 qualification against a selected immutable matching image.
// HARNESS_TEST_BROWSER_MODE=producer separately qualifies the pinned producer
// on a reference image; its results never qualify a managed implementation.
// HARNESS_TEST_BROWSER_MODE=pause qualifies the pausing of unused browsers and
// the image's browser defaults; it waits out the real idle time (2 minutes).
// Only the generated network-none fixture/container/volumes are affected.
import assert from 'node:assert/strict';
import { createHash, randomUUID } from 'node:crypto';
import { chown, mkdir, readFile, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';
import { withRuntimeFixture, runDockerExit } from './runtime-test-fixture.mjs';

let stage = 'setup';
const bootstrapSource = fileURLToPath(new URL('../src/Harness.BrowserRuntime/owned-cli-client.cjs', import.meta.url));
const mode = process.env.HARNESS_TEST_BROWSER_MODE ?? 'managed';
assert.ok(['managed', 'producer', 'pause'].includes(mode), 'Browser test mode must be managed, producer or pause');
await withRuntimeFixture(async fixture => {
  if (mode === 'managed') {
    await qualifyManaged(fixture, value => { stage = value; });
    return;
  }
  if (mode === 'pause') {
    await qualifyPause(fixture, value => { stage = value; });
    return;
  }
  const { name, workspace, uid, docker, marker } = fixture;
  const agent = randomUUID();
  const root = path.join(workspace, agent);
  for (const relative of ['', '.home', '.tmp', '.playwright']) {
    const directory = path.join(root, relative);
    await mkdir(directory, { recursive: true }); await chown(directory, uid, uid);
  }
  // Bind the canonical source read-only beside the actual pinned dependency.
  // No vendor/reference implementation or editable code copy is involved.
  const bootstrap = await readFile(bootstrapSource);
  const target = `/workspaces/${agent}`;
  // Resolve the pinned dependency from its actual read-only image directory.
  const environment = ['--workdir', target,
    '--env', `HOME=${target}/.home`, '--env', `TMPDIR=${target}/.tmp`,
    '--env', 'PLAYWRIGHT_BROWSERS_PATH=/opt/harness-browser/browsers',
    '--env', 'PLAYWRIGHT_MCP_SANDBOX=false', '--env', 'PLAYWRIGHT_MCP_BROWSER=chromium',
    '--env', 'NO_UPDATE_NOTIFIER=1'];
  const exec = (...args) => runDockerExit(['exec', ...environment, name, ...args], { timeout: 45_000 });
  const session = `conversation-${randomUUID().replaceAll('-', '')}`;
  const cli = (...args) => exec('/usr/local/bin/node', '/opt/harness-browser/owned-cli-client.cjs',
    '--json', `-s=${session}`, ...args);
  stage = 'pinned public program and ordinary receipt';
  const opened = await cli('open', 'about:blank');
  assert.equal(opened.exitCode, 200, opened.stderr.toString());
  assert.equal(JSON.parse(opened.stdout.toString()).session, session);
  stage = 'large backend receipt with bounded retention';
  const large = await cli('eval', '() => "x".repeat(100000)');
  assert.equal(large.exitCode, 200, large.stderr.toString());
  assert.ok(large.stdoutBytes > 100_000, 'Actual backend JSON was not larger than the tool output quota');
  assert.equal(large.stdout.length, 32_768);
  const next = await cli('eval', '() => 42');
  assert.equal(next.exitCode, 200, next.stderr.toString());
  assert.equal(JSON.parse(next.stdout.toString()).result, '42');
  stage = 'public argv and literal -- parity';
  const literalCode = '() => ["<&>","😀","--literal","quote\\\"value"]';
  const literal = await cli('eval', '--', literalCode);
  const original = await exec('/usr/local/bin/playwright-cli', '--json', `-s=${session}`, 'eval', '--', literalCode);
  assert.equal(literal.exitCode, 200, literal.stderr.toString());
  assert.equal(original.exitCode, 0, original.stderr.toString());
  assert.deepEqual(JSON.parse(literal.stdout.toString()), JSON.parse(original.stdout.toString()));
  stage = 'terminal backend error';
  const failed = await cli('eval', '() => { throw new Error("owned fixture backend error"); }');
  assert.equal(failed.exitCode, 201, failed.stderr.toString());
  assert.equal(JSON.parse(failed.stdout.toString()).isError, true);
  stage = 'unexpected exit has no completion receipt';
  const early = path.join(root, 'early-exit.cjs');
  await writeFile(early, 'process.stdout.write("{}\\n"); process.exit(0);\n', { mode: 0o444 });
  await chown(early, uid, uid);
  const unexpected = await exec('/usr/local/bin/node', '--require', `${target}/early-exit.cjs`,
    '/opt/harness-browser/owned-cli-client.cjs', '--json', `-s=${session}`, 'eval', '() => 99');
  assert.equal(unexpected.exitCode, 0, 'Unexpected generic exit was transformed into a completed-program receipt');
  assert.equal(unexpected.stdout.toString(), '{}\n');
  stage = 'local early validation and transport loss have no forged completion';
  const localError = await cli('not-a-cli-command');
  assert.equal(localError.exitCode, 1);
  assert.equal(JSON.parse(localError.stdout.toString()).isError, true);
  const lostSession = `conversation-${randomUUID().replaceAll('-', '')}`;
  const fakeServer = 'const fs=require("node:fs"),path=require("node:path"),net=require("node:net");'
    + 'const{createClientInfo}=require("/opt/harness-browser/node_modules/playwright-core/lib/tools/cli-client/registry");'
    + 'const c=createClientInfo(),name=process.argv[1],socket=path.join(process.env.TMPDIR,"lost.sock");'
    + 'fs.mkdirSync(c.daemonProfilesDir,{recursive:true});'
    + 'fs.writeFileSync(path.join(c.daemonProfilesDir,name+".session"),JSON.stringify({name,version:c.version,'
    + 'timestamp:Date.now(),socketPath:socket,workspaceDir:c.workspaceDir,cli:{},browser:{launchOptions:{}}}));'
    + 'net.createServer(connection=>connection.destroy()).listen(socket,()=>fs.writeFileSync("transport.ready","ready"));';
  await docker(['exec', '--detach', ...environment, name, '/usr/local/bin/node', '-e', fakeServer, '--', lostSession]);
  await marker(agent, 'transport.ready');
  const lost = await exec('/usr/local/bin/node', '/opt/harness-browser/owned-cli-client.cjs',
    '--json', `-s=${lostSession}`, 'eval', '() => 1');
  assert.equal(lost.exitCode, 1);
  assert.match(lost.stderr.toString(), /Session closed|socket|connect/i);
  stage = 'graceful public close';
  const closed = await cli('close');
  assert.equal(closed.exitCode, 200, closed.stderr.toString());
  console.log(JSON.stringify({ image: fixture.image,
    bootstrapSha256: createHash('sha256').update(bootstrap).digest('hex'),
    qualification: 'producer-only', boundedStdoutBytes: large.stdout.length,
    actualLargeResponseBytes: large.stdoutBytes,
    passed: ['public-program-receipt', 'large-response-full-drain-bounded-retention', 'subsequent-action',
      'public-argv-literal-parity', 'backend-error-receipt', 'unexpected-exit-no-receipt',
      'local-early-exit-no-forged-receipt', 'transport-rejection-no-receipt', 'graceful-close'] }));
}, { stage: () => stage, memory: '2g', cpus: '2', deadlineMs: 240_000,
  bindings: mode === 'producer' ? [{ source: bootstrapSource, target: '/opt/harness-browser/owned-cli-client.cjs' }] : [] });

async function qualifyPause(fixture, setStage) {
  const { image, name, workspace, uid, docker, request } = fixture;
  const initial = await request('/v1/file-executions/state');
  const fence = (await request('/v1/file-executions/reset', { fence: initial.value.fence })).value.fence;
  // One agent each, since a direct command resumes every browser of its agent.
  const sessions = [];
  for (const purpose of ['managed', 'direct', 'closed']) {
    const agent = randomUUID();
    for (const relative of ['', '.home', '.tmp', '.playwright']) {
      const directory = path.join(workspace, agent, relative);
      await mkdir(directory, { recursive: true }); await chown(directory, uid, uid);
    }
    sessions.push({ purpose, agent, conversation: randomUUID() });
  }
  const [managed, direct, closed] = sessions;
  const action = async (session, verb, args = {}) => {
    const result = await request('/v2/playwright', { agentId: session.agent, runId: randomUUID(),
      conversationId: session.conversation, fileFence: fence, arguments: { action: verb, ...args } }, 90_000);
    assert.equal(result.status, 200, JSON.stringify(result.value));
    assert.equal(result.value.status, 'succeeded', JSON.stringify(result.value));
    return result.value;
  };
  // Every process below one session's native owner, with its state and command line.
  const listTree = 'import os,json,sys; table={}\n'
    + 'for value in os.listdir("/proc"):\n'
    + ' if not value.isdigit(): continue\n'
    + ' try:\n'
    + '  stat=open("/proc/"+value+"/stat").read().rsplit(")",1)[1].split(); args=open("/proc/"+value+"/cmdline","rb").read(65537).split(b"\\0")\n'
    + '  table[int(value)]=(stat[0],int(stat[1]),args)\n'
    + ' except (FileNotFoundError,ProcessLookupError): pass\n'
    + 'owned={pid for pid,(_,_,args) in table.items() if b"--playwright-owner" in args and any(sys.argv[1].encode() in item for item in args)}\n'
    + 'assert len(owned)==1,owned\nroot=set(owned)\n'
    + 'while True:\n'
    + ' more={pid for pid,(_,parent,_) in table.items() if parent in owned}-owned\n'
    + ' if not more: break\n'
    + ' owned|=more\n'
    + 'print(json.dumps([{"state":table[pid][0],"command":b" ".join(table[pid][2]).decode("utf8","replace")} for pid in owned-root if table[pid][0]!="Z"]))';
  const nativeSession = session => `conversation-${session.conversation.replaceAll('-', '')}`;
  const tree = async session => JSON.parse(await docker(['exec', name, '/usr/bin/python3', '-c', listTree, nativeSession(session)]));
  const isPaused = async session => (await tree(session)).every(process => process.state === 'T');
  const cpuSeconds = async () => Number(/^usage_usec (\d+)$/m.exec(await docker(['exec', name, 'cat', '/sys/fs/cgroup/cpu.stat']))[1]) / 1e6;
  const cpuLoad = async () => { const before = await cpuSeconds(); await delay(4000); return (await cpuSeconds() - before) / 4; };

  setStage('animating pages with the image defaults');
  const animate = '() => { document.body.innerHTML = "<canvas width=1280 height=720>"; const c = document.querySelector("canvas").getContext("2d");'
    + ' window.frames_ = 0; const f = () => { for (let i = 0; i < 400; i++) { c.fillStyle = `hsl(${(i + window.frames_) % 360} 80% 50%)`;'
    + ' c.fillRect(Math.random() * 1280, Math.random() * 720, 90, 90); } window.frames_++; requestAnimationFrame(f); }; f(); return true; }';
  for (const session of sessions) {
    await action(session, 'open', { url: 'about:blank' });
    await action(session, 'evaluate', { code: animate });
  }
  const processes = await tree(managed);
  assert.ok(processes.some(process => process.command.includes('--type=renderer')));
  assert.ok(!processes.some(process => process.command.includes('--top-chrome-webui')), 'Chromium preloaded its unused address bar pages');
  assert.ok(!await isPaused(managed));
  const running = await cpuLoad();

  setStage('unused browsers are paused');
  const deadline = Date.now() + 150_000;
  while (!(await Promise.all(sessions.map(isPaused))).every(Boolean)) {
    assert.ok(Date.now() < deadline, 'Unused browsers were not paused');
    await delay(2000);
  }
  const paused = await cpuLoad();
  assert.ok(paused < 0.1 && paused < running / 5, `Paused browsers use ${paused} CPUs (${running} before)`);

  setStage('a managed action continues a paused browser');
  const first = await action(managed, 'evaluate', { code: '() => window.frames_' });
  assert.match(first.note, /was paused/);
  await delay(500);
  const second = await action(managed, 'evaluate', { code: '() => window.frames_' });
  assert.ok(second.result > first.result, `Animation did not continue: ${first.result}, ${second.result}`);
  assert.equal(second.note ?? null, null);
  assert.ok(await isPaused(direct) && await isPaused(closed), 'Another agent\'s browser was resumed');

  setStage('a direct CLI command continues a paused browser');
  const target = `/workspaces/${direct.agent}`;
  const answered = await runDockerExit(['exec', '--workdir', target, '--env', `HOME=${target}/.home`, '--env', `TMPDIR=${target}/.tmp`,
    name, '/usr/local/bin/playwright-cli', '--json', `-s=${nativeSession(direct)}`, 'eval', '() => window.frames_ > 0'], { timeout: 45_000 });
  assert.equal(answered.exitCode, 0, answered.stderr.toString());
  assert.equal(JSON.parse(answered.stdout.toString()).result, 'true');
  assert.ok(!await isPaused(direct));

  setStage('a paused browser closes in an orderly way');
  assert.ok(await isPaused(closed));
  const started = Date.now();
  assert.equal((await action(closed, 'close')).result.processSettlementConfirmed, true);
  for (const session of [managed, direct]) await action(session, 'close');
  console.log(JSON.stringify({ image, qualification: 'pause', cpusRunning: Number(running.toFixed(2)), cpusPaused: Number(paused.toFixed(3)),
    closeMilliseconds: Date.now() - started, passed: ['image-defaults', 'unused-paused', 'managed-action-continues', 'direct-command-continues', 'paused-close'] }));
}

async function qualifyManaged(fixture, setStage) {
  const { image, name, workspace, uid, docker, request, marker } = fixture;
  const bootstrapHash = await docker(['exec', name, '/usr/local/bin/node', '-e',
    'const fs=require("node:fs"),c=require("node:crypto");process.stdout.write(c.createHash("sha256").update(fs.readFileSync("/opt/harness-browser/owned-cli-client.cjs")).digest("hex"))']);
  assert.equal(bootstrapHash, createHash('sha256').update(await readFile(bootstrapSource)).digest('hex'),
    'Candidate bootstrap differs from the canonical source selected by this qualification');
  const agent = randomUUID();
  const root = path.join(workspace, agent);
  for (const relative of ['', '.home', '.tmp', '.playwright']) {
    const directory = path.join(root, relative);
    await mkdir(directory, { recursive: true }); await chown(directory, uid, uid);
  }
  const target = `/workspaces/${agent}`;
  const initial = await request('/v1/file-executions/state');
  const reset = await request('/v1/file-executions/reset', { fence: initial.value.fence });
  assert.equal(reset.status, 200);
  assert.equal(reset.value.settlementConfirmed, true);
  let fence = reset.value.fence;
  const conversation = randomUUID();
  const run = randomUUID();
  const payload = (selectedRun, selectedConversation, action, args = {}, selectedFence = fence) => ({
    agentId: agent, runId: selectedRun, conversationId: selectedConversation,
    fileFence: selectedFence, arguments: { action, ...args }
  });
  const action = async (selectedRun, selectedConversation, verb, args = {}, selectedFence = fence) => {
    const result = await request('/v2/playwright', payload(selectedRun, selectedConversation, verb, args, selectedFence), 90_000);
    assert.equal(result.status, 200, JSON.stringify(result.value));
    return result.value;
  };
  const closeRun = async selectedRun => {
    const result = await request('/v1/interactive', { action: 'close_run', agentId: agent, runId: selectedRun }, 35_000);
    assert.equal(result.status, 200, JSON.stringify(result.value));
    assert.equal(result.value.controlProtocolVersion, 4);
    assert.equal(result.value.foregroundSettlementConfirmed, true);
    return result.value;
  };
  setStage('managed native owner open and large receipt');
  const opened = await action(run, conversation, 'open', { url: 'about:blank' });
  assert.equal(opened.status, 'succeeded', JSON.stringify(opened));
  // The model-facing result deliberately compacts away the CLI's PID. Inspect
  // this generated fixture's real process independently, not an incidental DTO.
  const runtimeSession = `conversation-${conversation.replaceAll('-', '')}`;
  const inspectDaemon = 'import os,json,sys; found=[]\n'
    + 'for value in os.listdir("/proc"):\n'
    + ' if not value.isdigit(): continue\n'
    + ' try:\n'
    + '  args=open("/proc/"+value+"/cmdline","rb").read(65537).split(b"\\0")\n'
    + '  if args[:3] != [b"/usr/local/bin/node",b"/opt/harness-browser/node_modules/playwright-core/lib/entry/cliDaemon.js",sys.argv[1].encode()]: continue\n'
    + '  stat=open("/proc/"+value+"/stat").read().rsplit(")",1)[1].split(); parent=int(stat[1]);\n'
    + '  owner=open("/proc/"+str(parent)+"/cmdline","rb").read(4096).split(b"\\0");\n'
    + '  assert owner[0]==b"/app/harness-exec-launcher" and b"--playwright-owner" in owner\n'
    + '  found.append({"pid":int(value),"parent":parent,"start":stat[19]})\n'
    + ' except FileNotFoundError: pass\n'
    + 'assert len(found)==1, found\nprint(json.dumps(found[0]))';
  const daemon = JSON.parse(await docker(['exec', name, '/usr/bin/python3', '-c', inspectDaemon, runtimeSession]));
  const daemonPid = daemon.pid;
  assert.ok(Number.isSafeInteger(daemonPid) && daemonPid > 1);
  const large = await action(run, conversation, 'evaluate', { code: '() => "x".repeat(100000)' });
  assert.equal(large.status, 'output_limit_exceeded', JSON.stringify(large));
  const next = await action(run, conversation, 'evaluate', { code: '() => 42' });
  assert.equal(next.status, 'succeeded', JSON.stringify(next));
  assert.equal(next.result, 42);

  // The fixture owns this loopback server and deterministic file barriers. Its
  // response is held until the host releases it; no timing assumption establishes
  // backend admission, observer cancellation or foreground settlement.
  const server = 'const fs=require("node:fs"),http=require("node:http");'
    + 'http.createServer(async(req,res)=>{const key=req.url.slice(1);'
    + 'if(!/^held-[a-z0-9-]+$/.test(key)){res.writeHead(404);res.end();return;}'
    + 'fs.writeFileSync(key+".entered","ready");'
    + 'await new Promise(resolve=>{const done=()=>{if(fs.existsSync(key+".release")){watch.close();resolve();}};'
    + 'const watch=fs.watch(".",done);done();res.on("close",()=>{watch.close();resolve();});});'
    + 'if(!res.destroyed){res.writeHead(200,{"Content-Type":"text/html"});res.end("<title>Owned held page</title>");}'
    + '}).listen(18881,"127.0.0.1",()=>fs.writeFileSync("http.ready","ready"));';
  await docker(['exec', '--detach', '--workdir', target, name, '/usr/local/bin/node', '-e', server]);
  await marker(agent, 'http.ready');
  setStage('managed observation cancellation retains actual action');
  const held = `held-${randomUUID()}`;
  const observed = request('/v2/playwright', payload(run, conversation, 'goto',
    { url: `http://127.0.0.1:18881/${held}` }), 30_000, true);
  await marker(agent, `${held}.entered`);
  fixture.liveRequest.destroy(new Error('Intentional owned browser observer cancellation'));
  await assert.rejects(observed, /Intentional owned browser observer cancellation/);
  const blocked = await action(run, conversation, 'evaluate', { code: '() => 999' });
  assert.equal(blocked.status, 'execution_failed', JSON.stringify(blocked));
  assert.match(blocked.error, /preceding|still running|unconfirmed/i);
  await writeFile(path.join(root, `${held}.release`), 'release');
  // An idempotent run join is the actual registered foreground proof barrier.
  await closeRun(run);
  const nextRun = randomUUID();
  const preserved = await action(nextRun, conversation, 'evaluate', { code: '() => document.title' });
  assert.equal(preserved.status, 'succeeded', JSON.stringify(preserved));
  assert.equal(preserved.result, 'Owned held page');

  setStage('managed server recovery generation keeps idle conversation browser');
  const oldFence = fence;
  const beforeRecovery = await request('/v1/file-executions/state');
  const recovered = await request('/v1/file-executions/reset', { fence: beforeRecovery.value.fence });
  assert.equal(recovered.status, 200);
  assert.equal(recovered.value.settlementConfirmed, true);
  fence = recovered.value.fence;
  const stale = await request('/v2/playwright', payload(randomUUID(), conversation, 'evaluate',
    { code: '() => 333' }, oldFence));
  assert.equal(stale.status, 409, JSON.stringify(stale.value));
  const currentRun = randomUUID();
  const continuity = await action(currentRun, conversation, 'evaluate', { code: '() => document.title' });
  assert.equal(continuity.status, 'succeeded', JSON.stringify(continuity));
  assert.equal(continuity.result, 'Owned held page');

  setStage('managed foreign alias is never adopted or terminated');
  const foreignConversation = randomUUID();
  const foreignRun = randomUUID();
  const foreignSession = `conversation-${foreignConversation.replaceAll('-', '')}`;
  const manual = (...args) => runDockerExit(['exec', '--workdir', target,
    '--env', `HOME=${target}/.home`, '--env', `TMPDIR=${target}/.tmp`,
    '--env', 'PLAYWRIGHT_BROWSERS_PATH=/opt/harness-browser/browsers',
    '--env', 'PLAYWRIGHT_MCP_SANDBOX=false', '--env', 'PLAYWRIGHT_MCP_BROWSER=chromium',
    '--env', 'NO_UPDATE_NOTIFIER=1', name, '/usr/local/bin/playwright-cli',
    '--json', `-s=${foreignSession}`, ...args], { timeout: 45_000 });
  const manuallyOpened = await manual('open', 'about:blank');
  assert.equal(manuallyOpened.exitCode, 0, manuallyOpened.stderr.toString());
  const refused = await action(foreignRun, foreignConversation, 'open', { url: 'about:blank' });
  assert.equal(refused.status, 'execution_failed', JSON.stringify(refused));
  assert.match(refused.error, /outside|manual owner|not adopted/i);
  const refusedClose = await action(foreignRun, foreignConversation, 'close');
  assert.equal(refusedClose.status, 'execution_failed', JSON.stringify(refusedClose));
  const independent = await manual('eval', '() => 77');
  assert.equal(independent.exitCode, 0, independent.stderr.toString());
  assert.equal(JSON.parse(independent.stdout.toString()).result, '77');
  assert.equal((await manual('close')).exitCode, 0);
  await closeRun(foreignRun);

  setStage('lost CLI receipt retains foreground action until scoped owner proof');
  const lostConversation = randomUUID();
  const lostRun = randomUUID();
  const lostSession = `conversation-${lostConversation.replaceAll('-', '')}`;
  assert.equal((await action(lostRun, lostConversation, 'open', { url: 'about:blank' })).status, 'succeeded');
  const lostHeld = `held-${randomUUID()}`;
  const lostObserver = request('/v2/playwright', payload(lostRun, lostConversation, 'goto',
    { url: `http://127.0.0.1:18881/${lostHeld}` }), 30_000);
  await marker(agent, `${lostHeld}.entered`);
  const killClient = 'import os,signal,sys,json; matched=[]\n'
    + 'for value in os.listdir("/proc"):\n'
    + ' if not value.isdigit(): continue\n'
    + ' try:\n'
    + '  handle=os.pidfd_open(int(value)); args=open("/proc/"+value+"/cmdline","rb").read(262145).split(b"\\0")\n'
    + '  if len(args)>2 and args[0]==b"/usr/local/bin/node" and args[1]==b"/opt/harness-browser/owned-cli-client.cjs" and ("-s="+sys.argv[1]).encode() in args:\n'
    + '   signal.pidfd_send_signal(handle,signal.SIGKILL);matched.append(int(value))\n'
    + '  os.close(handle)\n'
    + ' except ProcessLookupError: pass\n'
    + ' except FileNotFoundError: pass\n'
    + 'assert len(matched)==1,matched\nprint(json.dumps(matched))';
  await docker(['exec', name, '/usr/bin/python3', '-c', killClient, lostSession]);
  const lostResult = await lostObserver;
  assert.equal(lostResult.status, 200);
  assert.equal(lostResult.value.status, 'execution_failed', JSON.stringify(lostResult.value));
  const unavailable = await action(lostRun, lostConversation, 'evaluate', { code: '() => 222' });
  assert.equal(unavailable.status, 'execution_failed', JSON.stringify(unavailable));
  const unconfirmed = await request('/v1/interactive', { action: 'close_run', agentId: agent, runId: lostRun }, 35_000);
  assert.notEqual(unconfirmed.status, 200, 'Lost receipt was acknowledged as physical foreground settlement');
  // This is a privileged private-runtime recovery controller, not a claim that
  // the full server's quarantined conversation guard admitted a new model run.
  const recoveryRun = randomUUID();
  const recoveredClose = await action(recoveryRun, lostConversation, 'close');
  assert.equal(recoveredClose.status, 'succeeded', JSON.stringify(recoveredClose));
  assert.equal(recoveredClose.result.processSettlementConfirmed, true);
  await closeRun(lostRun);
  await closeRun(recoveryRun);

  setStage('managed explicit close proves descendant settlement');
  const closed = await action(currentRun, conversation, 'close');
  assert.equal(closed.status, 'succeeded', JSON.stringify(closed));
  assert.equal(closed.result.processSettlementConfirmed, true);
  await closeRun(currentRun);
  const gone = await docker(['exec', name, '/usr/bin/python3', '-c',
    'import os,sys;sys.stdout.write("gone" if not os.path.exists("/proc/"+sys.argv[1]) else "present")', String(daemonPid)]);
  assert.equal(gone, 'gone');

  const ownership = async () => {
    const response = await request('/v2/playwright/owners', { fileFence: fence });
    assert.equal(response.status, 200, JSON.stringify(response.value));
    const value = response.value;
    assert.equal(value.controlProtocolVersion, 4);
    assert.deepEqual(value.fence, fence);
    assert.ok(Array.isArray(value.owners) && value.owners.length <= 8);
    const fields = ['agentId', 'conversationId', 'session', 'slotId', 'activityRevision', 'open',
      'hasNativeOwner', 'preparing', 'hasActiveOperations', 'hasUnsettledAction', 'cleanupInProgress',
      'hasOperationalFailure', 'settlementConfirmed', 'resourcesRetired'];
    const ids = new Set();
    const keys = new Set();
    for (const slot of value.owners) {
      assert.deepEqual(Object.keys(slot).sort(), [...fields].sort());
      assert.ok(Number.isSafeInteger(slot.slotId) && slot.slotId > 0);
      assert.ok(Number.isSafeInteger(slot.activityRevision) && slot.activityRevision >= 0);
      assert.equal(typeof slot.session, 'string');
      for (const field of fields.slice(5)) assert.equal(typeof slot[field], 'boolean', field);
      const key = JSON.stringify([slot.agentId, slot.conversationId, slot.session]);
      assert.ok(!ids.has(slot.slotId) && !keys.has(key), 'Catalogue repeated a resident identity');
      ids.add(slot.slotId); keys.add(key);
    }
    return value;
  };
  const selectedSlot = (catalog, selectedConversation) => {
    const selected = catalog.owners.filter(slot => slot.agentId === agent && slot.conversationId === selectedConversation);
    assert.equal(selected.length, 1);
    return selected[0];
  };
  const closeCaptured = async (catalog, selectedConversation) => {
    const expectedOwners = catalog.owners.filter(slot => slot.agentId === agent && slot.conversationId === selectedConversation);
    assert.ok(expectedOwners.length > 0, 'An initially empty scope must not issue a control-close request');
    const response = await request('/v2/playwright/close', {
      agentId: agent, conversationId: selectedConversation, fileFence: catalog.fence, expectedOwners
    }, 35_000);
    assert.equal(response.status, 200, JSON.stringify(response.value));
    assert.equal(response.value.controlProtocolVersion, 4);
    for (const field of ['controlAdmitted', 'settlementConfirmed', 'resourcesRetired'])
      assert.equal(typeof response.value[field], 'boolean', field);
    return response.value;
  };
  const confirmedControl = (response, count = 1) => {
    assert.equal(response.controlAdmitted, true, JSON.stringify(response));
    assert.equal(response.settlementConfirmed, true, JSON.stringify(response));
    assert.equal(response.resourcesRetired, true, JSON.stringify(response));
    assert.equal(response.ownersObserved, count);
    assert.equal(response.error, null);
  };
  const rejectedControl = response => {
    assert.equal(response.controlAdmitted, false, JSON.stringify(response));
    assert.equal(response.settlementConfirmed, false);
    assert.equal(response.resourcesRetired, false);
    assert.equal(response.ownersObserved, 0);
  };

  setStage('current ownership catalogue is bounded and read-only');
  const selectedConversation = randomUUID();
  const selectedRun = randomUUID();
  const selectedSession = `conversation-${selectedConversation.replaceAll('-', '')}`;
  assert.equal((await action(selectedRun, selectedConversation, 'open', { url: 'about:blank' })).status, 'succeeded');
  const captured = await ownership();
  const originalSlot = selectedSlot(captured, selectedConversation);
  assert.equal(originalSlot.hasNativeOwner, true);
  assert.equal(originalSlot.open, true);
  assert.equal(originalSlot.hasUnsettledAction, false);
  const secondRead = selectedSlot(await ownership(), selectedConversation);
  assert.equal(secondRead.slotId, originalSlot.slotId);
  assert.equal(secondRead.activityRevision, originalSlot.activityRevision, 'Reading ownership mutated admission state');

  setStage('stale activity snapshot is rejected before effects');
  assert.equal((await action(selectedRun, selectedConversation, 'evaluate',
    { code: '() => { window.catalogueMarker = 123; return window.catalogueMarker; }' })).result, 123);
  rejectedControl(await closeCaptured(captured, selectedConversation));
  assert.equal((await action(selectedRun, selectedConversation, 'evaluate',
    { code: '() => window.catalogueMarker' })).result, 123);

  setStage('unrelated scope does not invalidate an exact control close');
  const precise = await ownership();
  const selectedDaemon = JSON.parse(await docker(['exec', name, '/usr/bin/python3', '-c', inspectDaemon, selectedSession]));
  const independentConversation = randomUUID();
  const independentRun = randomUUID();
  assert.equal((await action(independentRun, independentConversation, 'open', { url: 'about:blank' })).status, 'succeeded');
  assert.equal((await action(independentRun, independentConversation, 'evaluate', { code: '() => 456' })).result, 456);
  confirmedControl(await closeCaptured(precise, selectedConversation));
  assert.equal((await action(independentRun, independentConversation, 'evaluate', { code: '() => 456' })).result, 456);
  assert.ok(!(await ownership()).owners.some(slot => slot.agentId === agent && slot.conversationId === selectedConversation));
  const exactDaemonGone = 'import sys\ntry:\n'
    + ' fields=open("/proc/"+sys.argv[1]+"/stat").read().rsplit(")",1)[1].split()\n'
    + ' print("gone" if fields[19]!=sys.argv[2] else "present")\n'
    + 'except FileNotFoundError: print("gone")';
  assert.equal((await docker(['exec', name, '/usr/bin/python3', '-c', exactDaemonGone,
    String(selectedDaemon.pid), selectedDaemon.start])).trim(), 'gone');

  setStage('old nonempty snapshot cannot close a replacement slot');
  assert.equal((await action(selectedRun, selectedConversation, 'open', { url: 'about:blank' })).status, 'succeeded');
  const replacement = selectedSlot(await ownership(), selectedConversation);
  assert.notEqual(replacement.slotId, originalSlot.slotId);
  rejectedControl(await closeCaptured(precise, selectedConversation));
  assert.equal((await action(selectedRun, selectedConversation, 'evaluate', { code: '() => 789' })).result, 789);
  confirmedControl(await closeCaptured(await ownership(), selectedConversation));
  confirmedControl(await closeCaptured(await ownership(), independentConversation));
  await closeRun(selectedRun);
  await closeRun(independentRun);
  console.log(JSON.stringify({ image, qualification: 'managed-runtime', bootstrapSha256: bootstrapHash,
    passed: ['managed-owner-open', 'large-terminal-receipt-preserves-usability', 'cancelled-observer-keeps-action-lease',
      'actual-run-scope-settlement', 'ordinary-cancellation-preserves-browser', 'generation-fence',
      'server-recovery-keeps-conversation-browser', 'foreign-alias-no-adoption-or-kill',
      'lost-client-no-false-foreground-settlement', 'scoped-owner-proof-recovery', 'explicit-close-descendant-proof',
      'bounded-read-only-ownership-catalogue', 'stale-activity-control-no-effects',
      'unrelated-scope-keeps-precise-control-valid', 'exact-control-descendant-proof',
      'old-nonempty-snapshot-cannot-close-replacement'] }));
}
