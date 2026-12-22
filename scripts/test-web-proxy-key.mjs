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
import tls from 'node:tls';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';

const repository = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const script = path.join(repository, 'deploy/nginx-proxy-key.sh');
const includePath = '/run/harness-proxy-key.conf';
const source = await readFile(path.join(repository, 'deploy/nginx.conf'), 'utf8');
assert.equal(source.split(includePath).length, 2, 'the web proxy includes the rendered key exactly once');
const nginxExecutable = process.env.HARNESS_TEST_NGINX_EXECUTABLE || 'nginx';
const key = 'Kx9_-+/=' + 'abcdefghijklmnopqrstuvwxyz0123456789ABCDEFGHIJKLMNOPQRSTUVWX';
const audioTicket = 'A'.repeat(64);
const failedAudioTicket = 'B'.repeat(64);
const oauthCode = 'fixture-oauth-code';
const oauthState = 'fixture-oauth-state';
const failedOAuthCode = 'fixture-failed-oauth-code';
const temporary = await mkdtemp(path.join(tmpdir(), 'harness-proxy-key-'));
await chmod(temporary, 0o700);

function render(value, output, extra = {}) {
  const environment = { PATH: process.env.PATH, ...extra };
  if (value !== undefined) environment.HARNESS_PROXY_KEY = value;
  return spawnSync('sh', [script, output], { env: environment, encoding: 'utf8' });
}

const seen = [];
const upstream = http.createServer((request, response) => {
  const names = [];
  const values = [];
  const identity = [];
  for (let index = 0; index < request.rawHeaders.length; index += 2) {
    if (/^x[-_]harness[-_]proxy[-_]key$/i.test(request.rawHeaders[index])) {
      names.push(request.rawHeaders[index]);
      values.push(request.rawHeaders[index + 1]);
    }
    if (/^x-harness-(client-verify|client-cert|companion-proxy-key)$/i.test(request.rawHeaders[index]))
      identity.push(request.rawHeaders[index]);
  }
  seen.push({ url: request.url, names, values, identity });
  request.resume();
  request.once('end', () => {
    if (request.url.endsWith(failedAudioTicket) || request.url.includes(`code=${failedOAuthCode}`)) {
      response.destroy();
      return;
    }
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
async function rawResponse(port, target, headerLines, host = 'harness.test') {
  const socket = net.connect(port, '127.0.0.1');
  await once(socket, 'connect', { signal: deadline });
  // Not end(): NGINX treats a half-closed client as an aborted request.
  socket.write(`GET ${target} HTTP/1.1\r\nHost: ${host}\r\nConnection: close\r\n` +
    headerLines.map(line => `${line}\r\n`).join('') + '\r\n');
  const chunks = [];
  for await (const chunk of socket) chunks.push(chunk);
  const text = Buffer.concat(chunks).toString('latin1');
  return { status: Number(text.match(/^HTTP\/1\.1 (\d{3})/)?.[1]), head: text.slice(0, text.indexOf('\r\n\r\n')) };
}

async function raw(port, target, headerLines) {
  return (await rawResponse(port, target, headerLines)).status;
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
  // The companion proxy holds its own key under its own variable and header.
  {
    const output = path.join(temporary, 'companion.conf');
    const parameters = { HARNESS_PROXY_KEY_VARIABLE: 'HARNESS_COMPANION_PROXY_KEY', HARNESS_PROXY_KEY_HEADER: 'X-Harness-Companion-Proxy-Key' };
    assert.notEqual(render(key, output, parameters).status, 0, 'the owner key must not satisfy the companion variable');
    assert.ok(!existsSync(output));
    const missing = render(undefined, output, parameters);
    assert.match(missing.stderr, /HARNESS_COMPANION_PROXY_KEY must be 32-512 characters/);
    assert.equal(render(undefined, output, { ...parameters, HARNESS_COMPANION_PROXY_KEY: key }).status, 0);
    assert.equal(await readFile(output, 'utf8'), `proxy_set_header X-Harness-Companion-Proxy-Key "${key}";\n`);
    for (const unsafe of [{ HARNESS_PROXY_KEY_VARIABLE: 'x; rm -rf /' }, { HARNESS_PROXY_KEY_VARIABLE: '1abc' }, { HARNESS_PROXY_KEY_HEADER: 'X: y;' }]) {
      const refused = render(key, path.join(temporary, 'unsafe.conf'), unsafe);
      assert.notEqual(refused.status, 0, JSON.stringify(unsafe));
      assert.ok(!existsSync(path.join(temporary, 'unsafe.conf')));
    }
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
  // Before a certificate exists the TLS listener rejects handshakes (deploy/nginx-tls-watcher.sh).
  const tlsReservation = net.createServer();
  tlsReservation.listen(0, '127.0.0.1');
  await once(tlsReservation, 'listening', { signal: deadline });
  const tlsPort = tlsReservation.address().port;
  await new Promise((resolve, reject) => tlsReservation.close(error => error ? reject(error) : resolve()));
  const rejectHandshake = path.join(temporary, 'tls-active.conf');
  await writeFile(rejectHandshake, 'ssl_reject_handshake on;\n');
  const configuration = include => source
    .replace('listen 80;', `listen 127.0.0.1:${port};`)
    .replace('listen 8443 ssl;', `listen 127.0.0.1:${tlsPort} ssl;`)
    .replace('/run/harness-tls/tls-active.conf', rejectHandshake)
    .replaceAll('http://server:8080', `http://127.0.0.1:${upstream.address().port}`)
    .replace(includePath, include)
    .replaceAll('/etc/nginx/snippets/harness-security-headers.conf', path.join(repository, 'deploy/nginx-security-headers.conf'))
    .replace('/usr/share/nginx/html', path.join(repository, 'web/public'));
  const document = include => `daemon off;\nmaster_process off;\npid ${temporary}/nginx.pid;\n` +
    `error_log stderr;\nevents { worker_connections 32; }\nhttp { access_log ${temporary}/access.log combined; ` +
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
  // A49 through the web proxy: the companion family answers 404 in every spelling, and a client's
  // copy of the identity headers never reaches the owner routes.
  const forged = ['X-Harness-Client-Verify: SUCCESS', 'X-Harness-Client-Cert: forged', 'X-Harness-Companion-Proxy-Key: forged'];
  const beforeFamily = seen.length;
  for (const target of ['/api/companion', '/api/companion/', '/api/companion/connect', '/api/Companion/connect', '/API/COMPANION/connect',
    '/api/%43ompanion/connect', '/api/compan%69on/enroll', '/api/./companion/connect'])
    assert.equal(await raw(port, target, forged), 404, target);
  assert.equal(seen.length, beforeFamily, 'a companion route reached the server through the web proxy');
  assert.equal(await raw(port, '/api/companions', forged), 200, 'only the exact family is refused');
  assert.deepEqual(seen.at(-1).identity, [], 'identity headers must never be forwarded to owner routes');
  for (const family of ['/api/voice-device-audio', '/API/VOICE-DEVICE-AUDIO', '/api/%76oice-device-audio']) {
    assert.equal(await raw(port, `${family}/${audioTicket}`, [...forged, 'X-Harness-Proxy-Key: forged']), 200);
    assert.deepEqual(seen.at(-1).values, [key], 'audio tickets still pass the owner proxy gate');
    assert.deepEqual(seen.at(-1).identity, [], 'audio tickets cannot carry client-supplied machine identity');
  }
  assert.equal(await raw(port, `/api/voice-device-audio/${failedAudioTicket}`, []), 502);
  for (const callback of ['/api/mcp/oauth/callback', '/API/MCP/OAUTH/CALLBACK/', '/api/mcp/oauth/%63allback']) {
    const target = `${callback}?code=${oauthCode}&state=${oauthState}`;
    assert.equal(await raw(port, target, forged), 200);
    assert.equal(seen.at(-1).url, target, 'the OAuth callback query must reach its handler');
    assert.deepEqual(seen.at(-1).values, [key], 'OAuth callbacks still pass the owner proxy gate');
    assert.deepEqual(seen.at(-1).identity, [], 'OAuth callbacks cannot carry client-supplied machine identity');
  }
  assert.equal(await raw(port, `/api/mcp/oauth/callback?code=${failedOAuthCode}&state=${oauthState}`, []), 502);
  const accessLog = await readFile(path.join(temporary, 'access.log'), 'utf8');
  assert.match(accessLog, /\/api\/settings/, 'ordinary requests retain their access log');
  for (const credential of [audioTicket, failedAudioTicket, oauthCode, oauthState, failedOAuthCode]) {
    assert.ok(!accessLog.includes(credential), 'private URL data leaked to the access log');
    assert.ok(!diagnostics.includes(credential), 'private URL data leaked to the error log');
  }
  await assert.rejects(new Promise((resolve, reject) => {
    const socket = tls.connect({ host: '127.0.0.1', port: tlsPort, rejectUnauthorized: false });
    socket.once('secureConnect', () => { socket.destroy(); resolve(); });
    socket.once('error', reject);
  }), 'the TLS listener must reject handshakes before a certificate exists');
  // Static paths are not proxied, so the key goes nowhere else. Pages exist only at the HTTPS origin, or on a
  // loopback name, where Compose serves plain HTTP (docs/setup.md).
  const before = seen.length;
  for (const target of ['/', '/settings?tab=accounts', '/index.html', '/assets/app.js'])
    for (const host of ['harness.test', '192.168.1.10', 'localhost.harness.test', '127.0.0.10']) {
      const { status, head } = await rawResponse(port, target, [], host);
      assert.equal(status, 308, `${host}${target}`);
      assert.ok(head.includes(`\r\nLocation: https://${host}${target}\r\n`), head);
    }
  for (const host of ['localhost', `localhost:${port}`, `127.0.0.1:${port}`, `[::1]:${port}`]) {
    const { status, head } = await rawResponse(port, '/favicon.svg', [], host);
    assert.equal(status, 200, `${host}: ${head}`);
  }
  assert.equal(seen.length, before, 'a non-API path reached the upstream');
  // Strict-Transport-Security is never sent over plain HTTP (RFC 6797 section 7.2), on any kind of response.
  // scripts/test-web-compression.mjs checks that the TLS listener sends it.
  for (const target of ['/', '/index.html', '/assets/x.js', '/api/settings', '/nginx-health', '/api/companion/connect']) {
    const { status, head } = await rawResponse(port, target, []);
    assert.ok(status > 0, target);
    assert.match(head, /\r\nX-Content-Type-Options: nosniff/i, `${target}: the security headers apply on port 80`);
    assert.doesNotMatch(head, /strict-transport-security/i, `${target}: HSTS sent over plain HTTP`);
  }
  assert.equal(exited, undefined, 'NGINX exited during the test');
  console.log(`Web proxy key: ${cases.length} client header variants each reached the upstream as exactly the configured key; ` +
    'invalid keys and a missing rendered file fail closed; the companion family is 404 in every spelling; no HSTS on port 80.');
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
