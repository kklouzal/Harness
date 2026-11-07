// Node24; Linux/Docker matching-image language-runtime gate (docs/language-packs.md).
// Requires HARNESS_TEST_EXEC_IMAGE (a locally built exec-runtime image of this checkout),
// HARNESS_TEST_LANGUAGE_PACK_TOOLS: a tools root holding every shipped pack, produced by
//   HARNESS_TEST_LANGUAGE_PACK_ARCHIVES=<archives> HARNESS_TEST_LANGUAGE_PACK_TOOLS=<dir> \
//     dotnet test ... --filter-method '*EveryShippedPackInstallsFromItsPinnedArtifacts'
// and HARNESS_TEST_ESLINT_DIR: a directory whose node_modules holds eslint (the container has no
// network to install it), produced by `npm install --prefix <dir> eslint@10.13.0`.
// The tools root is bind-mounted read-only at /opt/harness-tools exactly as in Kubernetes, the
// container has no network, the production 2 CPU / 3 GiB limits and the trusted launcher.
// Run as root (fixture ownership), from the repository root.
import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { chown, cp, mkdir, readFile, readdir, stat, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { withRuntimeFixture } from './runtime-test-fixture.mjs';

const tools = process.env.HARNESS_TEST_LANGUAGE_PACK_TOOLS;
assert.ok(tools && path.isAbsolute(tools), 'Set HARNESS_TEST_LANGUAGE_PACK_TOOLS to an installed tools root');
const eslintDirectory = process.env.HARNESS_TEST_ESLINT_DIR;
assert.ok(eslintDirectory && path.isAbsolute(eslintDirectory), 'Set HARNESS_TEST_ESLINT_DIR to a directory with node_modules/eslint');
await stat(path.join(eslintDirectory, 'node_modules', 'eslint', 'bin', 'eslint.js'));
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
  assert.match(run.stdout, /ruff 0\.17\.3/);
  assert.match(run.stdout, /\/opt\/harness-tools\/packs\/csharp\/[^/]+\/components\/dotnet-sdk\nhardlink\ntools-read-only/);
  summary.exec = run.stdout.trim().split('\n');
  assert.deepEqual((await readdir(files)).filter(name => name === 'forbidden'), []);
  await stat(path.join(tools, 'packs', 'index.json'));

  // Every further pack: diagnostics after an edit (sync with the before and after text, cold then
  // warm), the formatter where the pack has one, and one navigation request.
  async function edit(id, file, before, after, predicate, at = root, attempts = 10) {
    const started = Date.now();
    let reply;
    for (let attempt = 0; attempt < attempts; attempt++) {
      reply = await call('/v1/language/sync', { root: at, pack: { id, version: version(id) }, path: file, content: after,
        baselineContent: before, waitMilliseconds: 20_000 });
      if (reply.status === 'ok' && reply.current.some(predicate)) return { reply, ms: Date.now() - started };
      await new Promise(resolve => setTimeout(resolve, 2_000));
    }
    assert.fail(`${id} ${file}: expected diagnostic not reported after the edit: ${JSON.stringify(reply)}`);
  }
  const packCases = [
    { id: 'rust', file: 'rs/src/lib.rs', setup: async () => {
        await write('rs/Cargo.toml', '[package]\nname = "fixture"\nversion = "0.1.0"\nedition = "2021"\n\n[dependencies]\n');
        await write('rs/Cargo.lock', '# This file is automatically @generated by Cargo.\n# It is not intended for manual editing.\nversion = 4\n\n[[package]]\nname = "fixture"\nversion = "0.1.0"\n');
      },
      before: 'pub fn greet(name: &str) -> String {\n    format!("hello {name}")\n}\n',
      after: 'pub fn greet(name: &str) -> String {\n    format!("hello {name}")\n}\n\npub fn broken() -> i32 {\n    let text: i32 = "three";\n    text\n}\n',
      predicate: item => item.code === 'E0308', format: ['fn  main( ){}\n', 'fn main() {}\n'], symbol: 'greet' },
    { id: 'go', file: 'go/main.go', setup: () => write('go/go.mod', 'module example.com/fixture\n\ngo 1.27\n'),
      before: 'package main\n\nimport "fmt"\n\nfunc main() {\n\tfmt.Println("hi")\n}\n',
      after: 'package main\n\nimport "fmt"\n\nfunc main() {\n\tname := "world"\n\tfmt.Printf("hello %d\\n", name)\n}\n',
      predicate: item => item.source === 'printf', format: ['package main\nfunc  main(){ }\n', 'package main\n\nfunc main() {}\n'], symbol: 'main' },
    { id: 'bash', file: 'sh/run.sh', setup: async () => {},
      before: '#!/bin/bash\necho "ok"\n', after: '#!/bin/bash\ntarget=$1\nrm -rf $target/*\n',
      predicate: item => item.code === 'SC2115', symbol: null },
    { id: 'yaml', file: 'cfg/app.yaml', setup: async () => {},
      before: 'name: app\nitems:\n  - a\n', after: 'name: app\nitems:\n  - a\n bad: [unclosed\n',
      predicate: item => item.severity === 'error', format: ['a:   1\nb:\n    - x\n', 'a: 1\nb:\n  - x\n'], symbol: null },
    { id: 'json', file: 'cfg/data.json', setup: async () => {},
      before: '{ "name": "app" }\n', after: '{\n  "name": "app",\n}\n',
      predicate: item => item.code === '519', format: ['{"a":1,\n"b":[1,2]}\n', '{ "a": 1, "b": [1, 2] }\n'], symbol: null }
  ];
  for (const item of packCases) {
    stage = item.id;
    await item.setup();
    await write(item.file, item.before);
    const cold = await edit(item.id, item.file, item.before, item.after, item.predicate);
    await write(item.file, item.after);
    const warm = await edit(item.id, item.file, item.after, item.after + '\n', item.predicate);
    const result = { coldEditDiagnosticsMs: cold.ms, warmEditDiagnosticsMs: warm.ms };
    if (item.format) {
      const formatted = await format(item.id, item.file, item.format[0]);
      assert.equal(formatted.text, item.format[1], `${item.id} formatter`);
      result.formatMs = formatted.ms;
    }
    if (item.symbol) {
      const symbols = await navigate(item.id, 'symbols', item.file, 1, 1);
      assert.ok(symbols.symbols.some(symbol => symbol.name === item.symbol || symbol.name.startsWith(item.symbol)), JSON.stringify(symbols));
    }
    summary.packs[item.id] = result;
  }
  stage = 'json comments';
  await write('cfg/tsconfig.json', '{\n  // comments are valid here\n  "compilerOptions": {}\n}\n');
  const jsonc = await call('/v1/language/diagnostics', { root, pack: { id: 'json', version: version('json') }, path: 'cfg/tsconfig.json',
    directory: false, waitMilliseconds: 20_000 });
  assert.equal(jsonc.status, 'ok', JSON.stringify(jsonc));
  assert.deepEqual(jsonc.files[0].diagnostics, [], 'tsconfig.json is JSON with comments');
  // Every session's resident memory after one housekeeping sample, with the execution container's limits.
  await new Promise(resolve => setTimeout(resolve, 16_000));
  summary.sessionsAfterNewPacks = (await call('/v1/language/status', {})).sessions
    .map(session => ({ pack: session.packId, state: session.state, rssMiB: session.rssBytes === null ? null : Math.round(session.rssBytes / 1048576),
      error: session.error }));
  assert.ok(summary.sessionsAfterNewPacks.every(session => session.error === null), JSON.stringify(summary.sessionsAfterNewPacks));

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

  // Project checks (/v1/language/project-check) over one worktree seeded with known problems for
  // every pack that has checks. They run with the worktree read-only in either mode, keep their
  // caches outside it (a repeated run is incremental) and can be scoped to changed files.
  stage = 'project checks';
  const worktreePath = `/workspaces/projects/${projectId}/worktrees/${conversationId}`;
  // As CMake writes it: absolute file paths (clang-tidy prints the compile command's own spelling).
  await write('compile_commands.json', JSON.stringify([{ directory: `${worktreePath}/c`, file: `${worktreePath}/c/main.c`,
    command: `cc -std=c17 -Wall -c ${worktreePath}/c/main.c` }]) + '\n', hostWorktree);
  await write('c/main.c', '#include <stdlib.h>\n\nint value(int flag) {\n    int *pointer = NULL;\n    if (flag)\n' +
    '        pointer = malloc(sizeof(int));\n    return *pointer;\n}\n\nint main(void) { return value(0) / 2; }\n', hostWorktree);
  await write('py/app.py', 'import os\n\n\ndef handler(value):\n    try:\n        return value + missing_name\n    except:\n        return None\n', hostWorktree);
  await write('tsconfig.json', '{"compilerOptions":{"strict":true,"target":"es2022","module":"nodenext","noEmit":true},"include":["ts"]}\n', hostWorktree);
  await write('eslint.config.js', 'export default [{ files: ["src/**/*.js"], rules: { "no-unused-vars": "error", "no-undef": "error", "eqeqeq": "warn" } }];\n', hostWorktree);
  await write('package.json', '{ "name": "fixture", "version": "1.0.0", "type": "module", "private": true }\n', hostWorktree);
  await write('src/main.js', 'const unused = 1;\nexport function check(value) {\n  if (value == null) return missing;\n  return value;\n}\n', hostWorktree);
  await cp(path.join(eslintDirectory, 'node_modules'), path.join(hostWorktree, 'node_modules'), { recursive: true });
  for (const entry of await readdir(path.join(hostWorktree, 'node_modules'), { recursive: true }))
    await chown(path.join(hostWorktree, 'node_modules', entry), 1654, 1654);
  await chown(path.join(hostWorktree, 'node_modules'), 1654, 1654);
  await write('Cargo.toml', '[package]\nname = "fixture"\nversion = "0.1.0"\nedition = "2021"\n\n[dependencies]\n', hostWorktree);
  await write('Cargo.lock', '# This file is automatically @generated by Cargo.\n# It is not intended for manual editing.\nversion = 4\n\n[[package]]\nname = "fixture"\nversion = "0.1.0"\n', hostWorktree);
  await write('src/main.rs', 'fn add(a: i32, b: i32) -> i32 {\n    return a + b;\n}\n\nfn main() {\n    let unused = 3;\n    println!("{}", add(1, 2));\n}\n', hostWorktree);
  await write('go.mod', 'module example.com/fixture\n\ngo 1.27\n', hostWorktree);
  await write('main.go', 'package main\n\nimport "fmt"\n\nfunc main() {\n\tname := "world"\n\tfmt.Printf("hello %d\\n", name)\n' +
    '\tif name == name {\n\t\tfmt.Println("same")\n\t}\n}\n', hostWorktree);
  await write('util/util.go', 'package util\n\nfunc Broken() int {\n\treturn undefinedValue\n}\n', hostWorktree);
  await write('sh/run.sh', '#!/bin/bash\ntarget=$1\ncd /tmp\nrm -rf $target/*\necho "done: $target"\n', hostWorktree);
  const expected = {
    'c-cpp/clang-tidy': item => item.path === 'c/main.c' && item.code === 'clang-analyzer-core.NullDereference',
    'python/ruff': item => item.path === 'py/app.py' && item.code === 'F401',
    'typescript/tsc': item => item.path === 'ts/main.ts' && item.code === '2322',
    'typescript/eslint': item => item.path === 'src/main.js' && item.code === 'no-unused-vars' && item.severity === 'error',
    'rust/clippy': item => item.path === 'src/main.rs' && item.code === 'clippy::needless_return',
    'go/vet': item => item.path === 'main.go' && item.code === 'printf',
    'go/staticcheck': item => item.path === 'main.go' && item.code === 'SA4000',
    'bash/shellcheck': item => item.path === 'sh/run.sh' && item.code === 'SC2164'
  };
  const runtimeDirectories = /^(\.home|\.tmp|\.harness|\.tools)(\/|$)/;
  const listing = async () => (await readdir(hostWorktree, { recursive: true })).filter(name => !runtimeDirectories.test(name)).sort();
  const seeded = await listing();
  async function projectCheck(mode, changedPaths = null) {
    const reply = await call('/v1/language/project-check', { root: worktreeRoot(mode), packs: null, timeoutSeconds: 1200, changedPaths },
      1_300_000);
    return Object.fromEntries(reply.packs.map(result => [`${result.pack}/${result.check}`, result]));
  }
  summary.projectChecks = {};
  for (const [run, mode] of [['first', 'plan'], ['repeated', 'build']]) {
    const results = await projectCheck(mode);
    assert.deepEqual(Object.keys(results).sort(), Object.keys(expected).sort(), JSON.stringify(results));
    for (const [key, predicate] of Object.entries(expected)) {
      const result = results[key];
      assert.equal(result.status, 'ok', `${key}: ${JSON.stringify(result)}`);
      assert.ok(result.items.some(predicate), `${key} did not report its seeded problem: ${JSON.stringify(result.items)}`);
      summary.projectChecks[key] ??= {};
      summary.projectChecks[key][run] = { durationMs: result.durationMs, cpuMs: result.cpuMs,
        peakRssMiB: result.peakRssBytes === null ? null : Math.round(result.peakRssBytes / 1048576), totals: result.totals };
    }
    // A check never writes into the worktree, in Plan or Build mode.
    assert.deepEqual(await listing(), seeded, `${mode}: project checks changed the worktree`);
  }
  const scoped = await projectCheck('build', ['sh/run.sh', 'py/app.py', 'README.md']);
  assert.deepEqual(scoped['bash/shellcheck'].scopedPaths, ['sh/run.sh']);
  assert.deepEqual(scoped['python/ruff'].scopedPaths, ['py/app.py']);
  assert.ok(scoped['python/ruff'].items.some(expected['python/ruff']));
  for (const key of ['rust/clippy', 'go/vet', 'go/staticcheck', 'typescript/tsc', 'typescript/eslint', 'c-cpp/clang-tidy'])
    assert.equal(scoped[key].status, 'skipped', `${key} is not concerned by the changed files: ${JSON.stringify(scoped[key])}`);
  summary.projectChecks.scoped = Object.fromEntries(Object.entries(scoped).map(([key, result]) =>
    [key, { status: result.status, durationMs: result.durationMs, scopedPaths: result.scopedPaths }]));
  // The TypeScript pack's ESLint linter starts in this root (it has an ESLint configuration) and
  // reports the project's own ESLint findings after an edit.
  stage = 'eslint linter';
  const lintBefore = 'export function check(value) {\n  return value;\n}\n';
  const lintAfter = 'const unused = 1;\nexport function check(value) {\n  return value;\n}\n';
  const lint = await edit('typescript', 'src/main.js', lintBefore, lintAfter,
    item => item.source === 'eslint' && item.code === 'no-unused-vars', worktreeRoot('build'));
  summary.packs.typescript.eslintEditDiagnosticsMs = lint.ms;

  const caches = path.join(workspace, 'projects', projectId, 'caches', 'project-checks', conversationId);
  summary.projectChecks.caches = (await readdir(caches)).filter(name => !name.endsWith('.used')).sort();
  assert.ok(summary.projectChecks.caches.includes('rust.clippy') && summary.projectChecks.caches.includes('go.vet'));
}, { memory: '3g', cpus: '2', deadlineMs: 2_700_000, bindings: [{ source: tools, target: '/opt/harness-tools' }] })
  .catch(error => { error.message = `[${stage}] ${error.message}`; throw error; });
console.log(JSON.stringify(summary, null, 2));
