// Node24; Linux/Docker matching-image language-runtime gate (docs/language-packs.md).
// Requires HARNESS_TEST_EXEC_IMAGE (a locally built exec-runtime image of this checkout) and
// HARNESS_TEST_LANGUAGE_PACK_TOOLS: a tools root holding the four shipped packs, produced by
//   HARNESS_TEST_LANGUAGE_PACK_ARCHIVES=<archives> HARNESS_TEST_LANGUAGE_PACK_TOOLS=<dir> \
//     dotnet test ... --filter-method '*EveryShippedPackInstallsFromItsPinnedArtifacts'
// The tools root is bind-mounted read-only at /opt/harness-tools exactly as in Kubernetes, the
// container has no network, the production 2 CPU / 3 GiB limits and the trusted launcher.
// Run as root (fixture ownership), from the repository root.
import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { chown, mkdir, readFile, readdir, stat, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { withRuntimeFixture } from './runtime-test-fixture.mjs';

const tools = process.env.HARNESS_TEST_LANGUAGE_PACK_TOOLS;
assert.ok(tools && path.isAbsolute(tools), 'Set HARNESS_TEST_LANGUAGE_PACK_TOOLS to an installed tools root');
const index = JSON.parse(await readFile(path.join(tools, 'packs', 'index.json'), 'utf8'));
const version = id => {
  const entry = index.packs.find(item => item.id === id);
  assert.ok(entry, `Pack ${id} is not published in ${tools}`);
  return entry.version;
};

let stage = 'setup';
const summary = { packs: {} };
await withRuntimeFixture(async ({ workspace, request }) => {
  const agentId = randomUUID();
  const root = { kind: 'agent', agentId };
  const files = path.join(workspace, agentId);

  async function write(relative, text, base = files) {
    const target = path.join(base, relative);
    await mkdir(path.dirname(target), { recursive: true });
    await writeFile(target, text);
    for (let current = target; current.startsWith(base); current = path.dirname(current)) await chown(current, 1654, 1654);
  }

  async function call(route, body, timeout = 120_000) {
    const reply = await request(route, body, timeout);
    assert.equal(reply.status, 200, `${route} returned HTTP ${reply.status}: ${JSON.stringify(reply.value)}`);
    return reply.value;
  }

  // Cold starts (project loading) may outlast one bounded wait; analysis continues meanwhile.
  async function diagnose(id, file, predicate, attempts = 8, at = root) {
    const started = Date.now();
    let reply;
    for (let attempt = 0; attempt < attempts; attempt++) {
      reply = await call('/v1/language/diagnostics', { root: at, pack: { id, version: version(id) }, path: file, directory: false,
        waitMilliseconds: 20_000 });
      if (reply.status === 'ok' && reply.files[0]?.diagnostics.some(predicate)) return { reply, ms: Date.now() - started };
      await new Promise(resolve => setTimeout(resolve, 2_000));
    }
    assert.fail(`${id} ${file}: expected diagnostic not reported: ${JSON.stringify(reply)}`);
  }

  async function navigate(id, action, file, line, column, extra = {}, at = root) {
    const reply = await call('/v1/language/navigate', { root: at, pack: { id, version: version(id) }, action, path: file, line, column,
      newName: null, query: null, ...extra });
    assert.equal(reply.status, 'ok', `${id} ${action}: ${JSON.stringify(reply)}`);
    return reply.result;
  }

  async function format(id, file, content, at = root) {
    const reply = await call('/v1/language/format', { root: at, pack: { id, version: version(id) }, path: file,
      contentBase64: content === null ? null : Buffer.from(content).toString('base64') });
    assert.equal(reply.status, 'ok', `${id} format: ${JSON.stringify(reply)}`);
    return { text: reply.contentBase64 === null ? null : Buffer.from(reply.contentBase64, 'base64').toString(), ms: reply.durationMilliseconds };
  }

  stage = 'python';
  await write('py/app.py', 'import os\n\n\ndef total(values: list[int]) -> int:\n    count: int = "three"\n    return sum(values)+count\n');
  const python = await diagnose('python', 'py/app.py', item => item.code === 'reportAssignmentType');
  assert.ok(python.reply.files[0].diagnostics.some(item => item.code === 'F401'), 'ruff linter diagnostics missing');
  const pythonHover = await navigate('python', 'hover', 'py/app.py', 4, 5);
  assert.match(pythonHover.contents, /def total/);
  const pythonFormat = await format('python', 'py/app.py', 'x=1\n');
  assert.equal(pythonFormat.text, 'x = 1\n');
  summary.packs.python = { firstDiagnosticsMs: python.ms, formatMs: pythonFormat.ms };

  stage = 'c-cpp';
  await write('c/compile_flags.txt', '-std=c17\n-Wall\n');
  await write('c/main.c', '#include <stdio.h>\n\nint main(void) {\n    printf("hi\\n");\n    undeclared_fn();\n    return 0;\n}\n');
  const c = await diagnose('c-cpp', 'c/main.c', item => item.message.includes('undeclared_fn'));
  const cSymbols = await navigate('c-cpp', 'symbols', 'c/main.c', 1, 1);
  assert.ok(cSymbols.symbols.some(symbol => symbol.name === 'main'));
  const cFormat = await format('c-cpp', 'c/main.c', 'int  x=1;\n');
  assert.equal(cFormat.text, 'int x = 1;\n');
  summary.packs['c-cpp'] = { firstDiagnosticsMs: c.ms, formatMs: cFormat.ms };

  stage = 'typescript';
  await write('ts/tsconfig.json', '{"compilerOptions":{"strict":true,"target":"es2022","module":"nodenext"}}\n');
  await write('ts/src/util.ts', 'export function double(value: number): number {\n  return value * 2;\n}\n');
  await write('ts/src/main.ts', 'import { double } from "./util.js";\n\nexport const n: number = double("x");\n');
  const ts = await diagnose('typescript', 'ts/src/main.ts', item => item.code === '2345');
  const definition = await navigate('typescript', 'definition', 'ts/src/main.ts', 1, 10);
  assert.ok(definition.locations.some(location => location.path === 'ts/src/util.ts'), JSON.stringify(definition));
  const tsFormat = await format('typescript', 'ts/src/main.ts', "const a = {b:1}\n");
  assert.equal(tsFormat.text, 'const a = { b: 1 };\n');
  summary.packs.typescript = { firstDiagnosticsMs: ts.ms, formatMs: tsFormat.ms };

  stage = 'csharp';
  await write('cs/App/App.csproj', '<Project Sdk="Microsoft.NET.Sdk">\n  <PropertyGroup>\n    <OutputType>Exe</OutputType>\n' +
    '    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n');
  await write('cs/App/Program.cs', 'namespace App;\n\npublic static class Program\n{\n    public static int Main() => Helper.Value();\n}\n\n' +
    'internal static class Helper\n{\n    internal static int Value()   =>   "one";\n}\n');
  const csharp = await diagnose('csharp', 'cs/App/Program.cs', item => item.code === 'CS0029', 12);
  const references = await navigate('csharp', 'references', 'cs/App/Program.cs', 10, 25);
  assert.equal(references.locations.length, 2, JSON.stringify(references));
  const csharpFormat = await format('csharp', 'cs/App/Program.cs', 'class A {   int  X( ) => 1; }\n');
  assert.equal(csharpFormat.text, 'class A\n{\n    int X() => 1;\n}\n');
  summary.packs.csharp = { firstDiagnosticsMs: csharp.ms, formatMs: csharpFormat.ms };

  stage = 'resources';
  const status = await call('/v1/language/status', {});
  assert.equal(status.sessions.length, 3, 'The 3-session default bound should have evicted the least recently used session');
  // Resident memory is sampled by housekeeping (every 15 s); wait for one sample.
  await new Promise(resolve => setTimeout(resolve, 16_000));
  summary.sessions = (await call('/v1/language/status', {})).sessions
    .map(session => ({ pack: session.packId, state: session.state, rssMiB: session.rssBytes === null ? null : Math.round(session.rssBytes / 1048576),
      restarts: session.restarts, error: session.error }));
  summary.limits = status.limits;

  stage = 'toolchain and confinement';
  const state = (await request('/v1/file-executions/state')).value;
  const fence = (await request('/v1/file-executions/reset', { fence: state.fence })).value.fence;
  const run = await call('/v1/execute', { root, runId: randomUUID(), executionId: randomUUID(), timeoutSeconds: 60, fileFence: fence,
    command: 'dotnet --version && ruff --version && printf "%s\\n" "$DOTNET_ROOT" "$UV_LINK_MODE" && ' +
      '! touch /opt/harness-tools/forbidden 2>/dev/null && echo tools-read-only' });
  assert.equal(run.status, 'succeeded', JSON.stringify(run));
  assert.match(run.stdout, /^10\.0\.403\n/);
  assert.match(run.stdout, /ruff 0\.17\.2/);
  assert.match(run.stdout, /\/opt\/harness-tools\/packs\/csharp\/[^/]+\/components\/dotnet-sdk\nhardlink\ntools-read-only/);
  summary.exec = run.stdout.trim().split('\n');
  assert.deepEqual((await readdir(files)).filter(name => name === 'forbidden'), []);
  await stat(path.join(tools, 'packs', 'index.json'));

  // Coding worktree roots: the servers run under the worktree's sandbox policy. Plan mode leaves
  // the worktree read-only (only .harness/plans|exec-output|exec-jobs, .home and .tmp are
  // writable); every pack must still analyse, navigate and format through stdin there.
  stage = 'worktree roots';
  const projectId = randomUUID();
  const conversationId = randomUUID();
  const projectRoot = { kind: 'project', agentId, projectId, conversationId: null, mode: null };
  const worktreeRoot = mode => ({ kind: 'worktree', agentId, projectId, conversationId, mode });
  const hostWorktree = path.join(workspace, 'projects', projectId, 'worktrees', conversationId);
  const identity = { GIT_AUTHOR_NAME: 'Agent', GIT_AUTHOR_EMAIL: 'agent@harness.local', GIT_AUTHOR_DATE: '2026-10-26T12:00:00Z',
    GIT_COMMITTER_NAME: 'Harness', GIT_COMMITTER_EMAIL: 'harness@harness.local', GIT_COMMITTER_DATE: '2026-10-26T12:00:00Z' };
  async function git(args, environment = null) {
    const result = await call('/v1/git', { root: projectRoot, arguments: args, environment, stdin: null, timeoutSeconds: 60,
      executionId: randomUUID(), fileFence: fence });
    assert.equal(result.status, 'succeeded', `git ${args.join(' ')}: ${Buffer.from(result.stderr, 'base64').toString('utf8')}`);
    return Buffer.from(result.stdout, 'base64').toString('utf8').trim();
  }
  await git(['init', '--bare', '--initial-branch=main']);
  const seed = await git(['commit-tree', await git(['mktree']), '-m', 'seed'], identity);
  await git(['update-ref', 'refs/heads/main', seed]);
  await git(['worktree', 'add', '-b', 'harness/fixture', `/workspaces/projects/${projectId}/worktrees/${conversationId}`, 'main']);
  await write('py/app.py', 'def total(values: list[int]) -> int:\n    count: int = "three"\n    return sum(values)+count\n', hostWorktree);
  await write('c/compile_flags.txt', '-std=c17\n', hostWorktree);
  await write('c/main.c', 'int main(void) {\n    undeclared_fn();\n    return 0;\n}\n', hostWorktree);
  await write('ts/tsconfig.json', '{"compilerOptions":{"strict":true,"target":"es2022","module":"nodenext"}}\n', hostWorktree);
  await write('ts/main.ts', 'export const n: number = "x";\n', hostWorktree);
  await write('cs/App/App.csproj', '<Project Sdk="Microsoft.NET.Sdk">\n  <PropertyGroup>\n    <OutputType>Exe</OutputType>\n' +
    '    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n', hostWorktree);
  await write('cs/App/Program.cs', 'namespace App;\n\npublic static class Program\n{\n    public static int Main() => Helper.Value();\n}\n\n' +
    'internal static class Helper\n{\n    internal static int Value() => "one";\n}\n', hostWorktree);
  const before = (await readdir(hostWorktree, { recursive: true })).sort();
  summary.worktree = {};
  for (const mode of ['plan', 'build']) {
    const at = worktreeRoot(mode);
    const cases = [
      ['python', 'py/app.py', item => item.code === 'reportAssignmentType'],
      ['c-cpp', 'c/main.c', item => item.message.includes('undeclared_fn')],
      ['typescript', 'ts/main.ts', item => item.code === '2322'],
      ['csharp', 'cs/App/Program.cs', item => item.code === 'CS0029']];
    const timings = {};
    for (const [id, file, predicate] of cases) timings[id] = (await diagnose(id, file, predicate, id === 'csharp' ? 12 : 8, at)).ms;
    const symbols = await navigate('csharp', 'symbols', 'cs/App/Program.cs', 1, 1, {}, at);
    assert.ok(symbols.symbols.some(symbol => symbol.name.startsWith('Helper')), JSON.stringify(symbols));
    assert.equal((await format('python', 'py/app.py', 'x=1\n', at)).text, 'x = 1\n');
    const sessions = (await call('/v1/language/status', {})).sessions.filter(session => session.rootKey.toLowerCase() === `worktree:${agentId}:${projectId}:${conversationId}:${mode}`);
    assert.ok(sessions.length > 0 && sessions.every(session => session.error === null), JSON.stringify(sessions));
    summary.worktree[mode] = timings;
    if (mode === 'plan') {
      // Nothing outside the plan-writable directories and the root's runtime .tools/bin (prepared
      // by ExecSandboxRoots for every worktree root, as for exec) changed in the read-only worktree.
      const runtime = /^(\.home|\.tmp|\.harness|\.tools)(\/|$)/;
      const after = (await readdir(hostWorktree, { recursive: true })).sort().filter(name => !runtime.test(name));
      assert.deepEqual(after, before.filter(name => !runtime.test(name)));
    }
  }
}, { memory: '3g', cpus: '2', deadlineMs: 900_000, bindings: [{ source: tools, target: '/opt/harness-tools' }] })
  .catch(error => { error.message = `[${stage}] ${error.message}`; throw error; });
console.log(JSON.stringify(summary, null, 2));
