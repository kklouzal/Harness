// Node24, repository-root cwd; requires the existing NGINX executable (no install).
// Verifies the web proxy key contract (docs/architecture.md#trust-boundaries): the checked-in
// entrypoint script renders only a safe key, the checked-in proxy sends exactly that key on
// every /api request whatever the client sent, and NGINX does not start without the rendered
// file. Uses only ephemeral loopback listeners and an owned temporary directory.
import assert from 'node:assert/strict';
import { spawn, spawnSync } from 'node:child_process';
import { once } from 'node:events';
import { chmod, mkdtemp, readFile, rm, stat, writeFile } from 'node:fs/promises';
import { existsSync } from 'node:fs';
import http from 'node:http';
import net from 'node:net';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';

const repository = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const script = path.join(repository, 'deploy/nginx-proxy-key.sh');
const includePath = '/run/harness-proxy-key.conf';
const source = await readFile(path.join(repository, 'deploy/nginx.conf'), 'utf8');
const apiLocation = source.match(/location \/api\/ \{([^}]*)\}/)?.[1];
assert.ok(apiLocation?.includes(`include ${includePath};`), 'the /api location includes the rendered key');
assert.equal(source.split(includePath).length, 2, 'the key is included exactly once, in the /api location');
const nginxExecutable = process.env.HARNESS_TEST_NGINX_EXECUTABLE || 'nginx';
const key = 'Kx9_-+/=' + 'abcdefghijklmnopqrstuvwxyz0123456789ABCDEFGHIJKLMNOPQRSTUVWX';
const temporary = await mkdtemp(path.join(tmpdir(), 'harness-proxy-key-'));
await chmod(temporary, 0o700);

function render(value, output) {
  const environment = { PATH: process.env.PATH };
  if (value !== undefined) environment.HARNESS_PROXY_KEY = value;
  return spawnSync('sh', [script, output], { env: environment, encoding: 'utf8' });
}

const seen = [];
const upstream = http.createServer((request, response) => {
  const names = [];
  const values = [];
  for (let index = 0; index < request.rawHeaders.length; index += 2) {
    if (/^x[-_]harness[-_]proxy[-_]key$/i.test(request.rawHeaders[index])) {
      names.push(request.rawHeaders[index]);
      values.push(request.rawHeaders[index + 1]);
    }
  }
  seen.push({ url: request.url, names, values });
  request.resume();
  request.once('end', () => {
    response.writeHead(200, { 'Content-Type': 'application/json' });
    response.end('{}');
  });
});
let nginx;
let diagnostics = '';
let exited;
let exitPromise;
let primaryFailure;
let reservation;
const deadline = AbortSignal.timeout(60_000);

// A raw request, so duplicate and underscore header spellings reach NGINX unchanged.
async function raw(port, target, headerLines) {
  const socket = net.connect(port, '127.0.0.1');
  await once(socket, 'connect', { signal: deadline });
  // Not end(): NGINX treats a half-closed client as an aborted request.
  socket.write(`GET ${target} HTTP/1.1\r\nHost: harness.test\r\nConnection: close\r\n` +
    headerLines.map(line => `${line}\r\n`).join('') + '\r\n');
  const chunks = [];
  for await (const chunk of socket) chunks.push(chunk);
  const text = Buffer.concat(chunks).toString('latin1');
  return Number(text.match(/^HTTP\/1\.1 (\d{3})/)?.[1]);
}

try {
  // The entrypoint script: a missing, short, long or configuration-unsafe key renders nothing.
  for (const invalid of [undefined, '', 'a'.repeat(31), 'a'.repeat(513), key + '"', key + '$host', key + ';',
    key + ' x', key + '\nproxy_pass http://elsewhere', key + '\\', key + '{', key + 'é']) {
    const output = path.join(temporary, 'invalid.conf');
    const result = render(invalid, output);
    assert.notEqual(result.status, 0, `invalid key accepted: ${JSON.stringify(invalid)}`);
    assert.match(result.stderr, /HARNESS_PROXY_KEY must be 32-512 characters/);
    assert.ok(!existsSync(output) && !existsSync(`${output}.new`), 'an invalid key rendered a file');
  }
  for (const valid of ['a'.repeat(32), 'Z'.repeat(512), key]) {
    const output = path.join(temporary, 'valid.conf');
    const result = render(valid, output);
    assert.equal(result.status, 0, result.stderr);
    assert.equal(await readFile(output, 'utf8'), `proxy_set_header X-Harness-Proxy-Key "${valid}";\n`);
    assert.equal((await stat(output)).mode & 0o777, 0o600);
  }
  const rendered = path.join(temporary, 'harness-proxy-key.conf');
  assert.equal(render(key, rendered).status, 0);

  upstream.listen(0, '127.0.0.1');
  await once(upstream, 'listening', { signal: deadline });
  reservation = net.createServer();
  reservation.listen(0, '127.0.0.1');
  await once(reservation, 'listening', { signal: deadline });
  const port = reservation.address().port;
  await new Promise((resolve, reject) => reservation.close(error => error ? reject(error) : resolve()));
  const configuration = include => source
    .replace('listen 80;', `listen 127.0.0.1:${port};`)
    .replace('http://server:8080', `http://127.0.0.1:${upstream.address().port}`)
    .replace(includePath, include)
    .replaceAll('/etc/nginx/snippets/harness-security-headers.conf', path.join(repository, 'deploy/nginx-security-headers.conf'))
    .replace('/usr/share/nginx/html', path.join(repository, 'web/public'));
  const document = include => `daemon off;\nmaster_process off;\npid ${temporary}/nginx.pid;\n` +
    `error_log stderr;\nevents { worker_connections 32; }\nhttp { access_log off; ` +
    `client_body_temp_path ${temporary}/body; proxy_temp_path ${temporary}/proxy;\n${configuration(include)}\n}\n`;

  // Without the rendered file (a container whose entrypoint did not render it), NGINX refuses to start.
  const missingPath = path.join(temporary, 'missing.conf');
  await writeFile(missingPath, document(path.join(temporary, 'not-rendered.conf')));
  const missing = spawnSync(nginxExecutable, ['-t', '-p', temporary, '-c', missingPath], { encoding: 'utf8' });
  assert.notEqual(missing.status, 0, 'NGINX accepted a configuration without the rendered key');
  assert.match(missing.stderr, /not-rendered\.conf/);

  const configPath = path.join(temporary, 'nginx.conf');
  await writeFile(configPath, document(rendered));
  nginx = spawn(nginxExecutable, ['-p', temporary, '-c', configPath], { stdio: ['ignore', 'pipe', 'pipe'] });
  const capture = chunk => { diagnostics = (diagnostics + chunk).slice(-65_536); };
  nginx.stdout.on('data', capture);
  nginx.stderr.on('data', capture);
  exitPromise = new Promise(resolve => {
    nginx.once('error', error => { exited = error; resolve(); });
    nginx.once('exit', (code, signal) => { exited = { code, signal }; resolve(); });
  });
  let ready = false;
  for (let attempt = 0; attempt < 100 && !ready; attempt++) {
    if (exited) throw new Error(`NGINX fixture failed: ${JSON.stringify(exited)}\n${diagnostics}`);
    try { ready = await raw(port, '/api/ready-probe', []) === 200; }
    catch (error) { if (deadline.aborted) throw error; }
    if (!ready) await delay(20, undefined, { signal: deadline });
  }
  assert.ok(ready, `NGINX did not become ready\n${diagnostics}`);

  const cases = [
    { name: 'no client copy', headers: [] },
    { name: 'a forged copy', headers: ['X-Harness-Proxy-Key: forged-0123456789abcdef0123456789'] },
    { name: 'the real key sent by the client', headers: [`X-Harness-Proxy-Key: ${key}`] },
    { name: 'two forged copies in other cases', headers: ['x-harness-proxy-key: one', 'X-HARNESS-PROXY-KEY: two'] },
    { name: 'an underscore spelling', headers: ['X_Harness_Proxy_Key: forged'] },
    { name: 'an empty copy', headers: ['X-Harness-Proxy-Key:'] },
  ];
  for (const { name, headers } of cases) {
    const before = seen.length;
    assert.equal(await raw(port, '/api/settings?case=1', headers), 200, name);
    assert.equal(seen.length, before + 1, name);
    const { names, values } = seen.at(-1);
    assert.deepEqual(values, [key], `${name}: the upstream must receive exactly the configured key`);
    assert.deepEqual(names.map(value => value.toLowerCase()), ['x-harness-proxy-key'], name);
  }
  // Static paths are not proxied, so the key goes nowhere else.
  const before = seen.length;
  assert.equal(await raw(port, '/index.html', []), 404);
  assert.equal(seen.length, before, 'a non-API path reached the upstream');
  assert.equal(exited, undefined, 'NGINX exited during the test');
  console.log(`Web proxy key: ${cases.length} client header variants each reached the upstream as exactly the configured key; ` +
    'invalid keys and a missing rendered file fail closed.');
} catch (failure) { primaryFailure = failure; }
finally {
  const failures = primaryFailure ? [primaryFailure] : [];
  try {
    if (nginx && !exited) nginx.kill('SIGQUIT');
    if (exitPromise) {
      await Promise.race([exitPromise, delay(2000)]);
      if (!exited) { nginx.kill('SIGKILL'); await exitPromise; }
    }
  } catch (failure) { failures.push(failure); }
  try {
    if (reservation) await new Promise((resolve, reject) => reservation.close(error =>
      error && error.code !== 'ERR_SERVER_NOT_RUNNING' ? reject(error) : resolve()));
  } catch (failure) { failures.push(failure); }
  try {
    upstream.closeAllConnections();
    await new Promise((resolve, reject) => upstream.close(error => error && error.code !== 'ERR_SERVER_NOT_RUNNING' ? reject(error) : resolve()));
  } catch (failure) { failures.push(failure); }
  if (!nginx || exited) {
    try { await rm(temporary, { recursive: true, force: false }); }
    catch (failure) { failures.push(failure); }
  } else failures.push(new Error(`NGINX lifetime is unconfirmed; retained fixture configuration: ${temporary}`));
  if (failures.length) throw new AggregateError(failures, 'Web proxy key verification or owned cleanup failed');
}
