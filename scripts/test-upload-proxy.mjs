// Node24, repository-root cwd; requires the existing NGINX executable (no install).
// Uses only ephemeral loopback listeners and an owned temporary directory. Tests
// the checked-in proxy, not attachment persistence or a production deployment.
import assert from 'node:assert/strict';
import { spawn, spawnSync } from 'node:child_process';
import { once } from 'node:events';
import { chmod, mkdtemp, readdir, readFile, rm, writeFile } from 'node:fs/promises';
import http from 'node:http';
import net from 'node:net';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';

const repository = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const maximum = 256 * 1024 * 1024 + 64 * 1024;
const source = await readFile(path.join(repository, 'deploy/nginx.conf'), 'utf8');
assert.equal(Number(source.match(/client_max_body_size\s+(\d+)\s*;/)?.[1]), maximum);
const temporary = await mkdtemp(path.join(tmpdir(), 'harness-upload-proxy-'));
await chmod(temporary, 0o700);
let admitted = 0;
const upstream = http.createServer(async (request, response) => {
  let bytes = 0;
  try {
    for await (const chunk of request) bytes += chunk.length;
    admitted++;
    response.writeHead(200, { 'Content-Type': 'application/json' });
    response.end(JSON.stringify({ bytes }));
  } catch {
    response.destroy();
  }
});
let nginx;
let diagnostics = '';
let exited;
let exitPromise;
let primaryFailure;
let reservation;
const deadline = AbortSignal.timeout(60_000);
try {
  upstream.listen(0, '127.0.0.1');
  await once(upstream, 'listening', { signal: deadline });
  reservation = net.createServer();
  reservation.listen(0, '127.0.0.1');
  await once(reservation, 'listening', { signal: deadline });
  const port = reservation.address().port;
  await new Promise((resolve, reject) => reservation.close(error => error ? reject(error) : resolve()));
  // The proxy key directive the image's entrypoint renders (deploy/nginx-proxy-key.sh);
  // scripts/test-web-proxy-key.mjs covers its contract.
  const proxyKeyConfiguration = path.join(temporary, 'harness-proxy-key.conf');
  const rendered = spawnSync('sh', [path.join(repository, 'deploy/nginx-proxy-key.sh'), proxyKeyConfiguration],
    { env: { PATH: process.env.PATH, HARNESS_PROXY_KEY: 'k'.repeat(64) }, encoding: 'utf8' });
  assert.equal(rendered.status, 0, rendered.stderr);
  const configuration = source
    .replace(/^\s*(listen 8443 ssl|http2 on|ssl_protocols [^;]+|include \/run\/harness-tls\/tls-active\.conf);$/gm, '')
    .replace('listen 80;', `listen 127.0.0.1:${port};`)
    .replaceAll('http://server:8080', `http://127.0.0.1:${upstream.address().port}`)
    .replace('/run/harness-proxy-key.conf', proxyKeyConfiguration)
    .replaceAll('/etc/nginx/snippets/harness-security-headers.conf', path.join(repository, 'deploy/nginx-security-headers.conf'))
    .replace('/usr/share/nginx/html', path.join(repository, 'web/dist'));
  assert.ok(configuration.includes(`listen 127.0.0.1:${port};`));
  const configPath = path.join(temporary, 'nginx.conf');
  await writeFile(configPath, `daemon off;\nmaster_process off;\npid ${temporary}/nginx.pid;\n` +
    `error_log stderr;\nevents { worker_connections 32; }\nhttp { access_log off; ` +
    `client_body_temp_path ${temporary}/body; proxy_temp_path ${temporary}/proxy;\n${configuration}\n}\n`);
  nginx = spawn(process.env.HARNESS_TEST_NGINX_EXECUTABLE || 'nginx', ['-p', temporary, '-c', configPath],
    { stdio: ['ignore', 'pipe', 'pipe'] });
  const capture = chunk => { diagnostics = (diagnostics + chunk).slice(-65_536); };
  nginx.stdout.on('data', capture);
  nginx.stderr.on('data', capture);
  exitPromise = new Promise(resolve => {
    nginx.once('error', error => { exited = error; resolve(); });
    nginx.once('exit', (code, signal) => { exited = { code, signal }; resolve(); });
  });
  const url = `http://127.0.0.1:${port}/api/upload-boundary-probe`;
  let ready = false;
  for (let attempt = 0; attempt < 100; attempt++) {
    if (exited) throw new Error(`NGINX fixture failed: ${JSON.stringify(exited)}\n${diagnostics}`);
    try {
      const response = await fetch(url, { signal: deadline });
      await response.arrayBuffer();
      ready = response.status === 200;
    } catch (error) { if (deadline.aborted) throw error; }
    if (ready) break;
    await delay(20, undefined, { signal: deadline });
  }
  assert.ok(ready, 'NGINX did not become ready');

  async function send(bytes, chunked = false) {
    return new Promise((resolve, reject) => {
      let responding = false;
      const request = http.request(url, { method: 'POST', signal: deadline,
        headers: { 'Content-Type': 'application/octet-stream', ...(chunked ? {} : { 'Content-Length': String(bytes) }) } });
      request.once('response', async response => {
        responding = true;
        const chunks = [];
        let received = 0;
        try {
          for await (const chunk of response) {
            received += chunk.length;
            assert.ok(received <= 16_384, 'fixture response exceeded bound');
            chunks.push(chunk);
          }
          resolve({ status: response.statusCode, text: Buffer.concat(chunks).toString('utf8') });
        } catch (error) { reject(error); }
      });
      request.once('error', error => { if (!responding) reject(error); });
      const block = Buffer.alloc(65_536, 0x61);
      let sent = 0;
      function pump() {
        while (sent < bytes && !responding && !request.destroyed) {
          const count = Math.min(block.length, bytes - sent);
          sent += count;
          if (!request.write(block.subarray(0, count))) { request.once('drain', pump); return; }
        }
        if (!request.destroyed) request.end();
      }
      pump();
    });
  }

  for (const bytes of [11 * 1024 * 1024 + 1, 25 * 1024 * 1024 + 64 * 1024 + 1, maximum]) {
    const before = admitted;
    const response = await send(bytes);
    assert.equal(response.status, 200);
    assert.equal(JSON.parse(response.text).bytes, bytes);
    assert.equal(admitted, before + 1);
    // Streamed, not spooled: the web Pod's body cache is a 32 MiB emptyDir (specification 16.3).
    const spooled = (await readdir(path.join(temporary, 'body'), { recursive: true }).catch(() => [])).length;
    assert.equal(spooled, 0, 'NGINX spooled the request body');
  }
  for (const chunked of [false, true]) {
    const before = admitted;
    assert.equal((await send(maximum + 1, chunked)).status, 413);
    assert.equal(admitted, before, 'oversized upload reached the upstream');
  }
  assert.equal(exited, undefined, 'NGINX exited during the test');
  console.log('Upload proxy: three admitted boundary bodies and two rejected oversized bodies passed.');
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
  if (failures.length) throw new AggregateError(failures, 'Upload proxy verification or owned cleanup failed');
}
