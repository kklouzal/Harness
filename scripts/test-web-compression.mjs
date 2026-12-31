// Node24, repository-root cwd; requires the existing NGINX executable and OpenSSL (no install).
// Uses only ephemeral loopback listeners and an owned temporary directory. Tests the
// checked-in web proxy's compression contract, not a production deployment:
// precompressed static assets, on-the-fly API JSON, and uncompressed incremental SSE; and the
// TLS listener's Strict-Transport-Security header.
// Over HTTPS with a throwaway certificate: on port 80 every page redirects (deploy/nginx.conf).
import assert from 'node:assert/strict';
import { spawn, spawnSync } from 'node:child_process';
import { once } from 'node:events';
import { chmod, mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import http from 'node:http';
import https from 'node:https';
import net from 'node:net';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';
import { brotliCompressSync, gunzipSync, gzipSync } from 'node:zlib';

const repository = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const source = await readFile(path.join(repository, 'deploy/nginx.conf'), 'utf8');
const dockerfile = await readFile(path.join(repository, 'web/Dockerfile'), 'utf8');
assert.match(dockerfile, /gzip -9 -k -n/, 'the web image must precompress static assets');
assert.match(dockerfile, /&& node brotli-assets\.mjs/, 'the web image must make the Brotli copies');
const temporary = await mkdtemp(path.join(tmpdir(), 'harness-web-compression-'));
await chmod(temporary, 0o700);
const html = path.join(temporary, 'html');
await mkdir(path.join(html, 'assets'), { recursive: true });
const script = `export const values = ${JSON.stringify(Array.from({ length: 4000 }, (_, index) => `value-${index}`))};\n`;
const precompressed = gzipSync(script, { level: 9 });
await writeFile(path.join(html, 'assets', 'app-fixture.js'), script);
await writeFile(path.join(html, 'assets', 'app-fixture.js.gz'), precompressed);
const brotli = brotliCompressSync(script);
await mkdir(path.join(html, 'brotli', 'assets'), { recursive: true });
await writeFile(path.join(html, 'brotli', 'assets', 'app-fixture.js'), brotli);
await writeFile(path.join(html, 'assets', 'font-fixture.woff2'), 'font');
await writeFile(path.join(html, 'index.html'), '<!doctype html><title>fixture</title>');
const json = JSON.stringify({ rows: Array.from({ length: 3000 }, (_, index) => ({ index, text: `row ${index} text` })) });
let releaseStream;
const streamReleased = new Promise(resolve => { releaseStream = resolve; });
const upstream = http.createServer((request, response) => {
  if (request.url === '/api/rows') {
    response.writeHead(200, { 'Content-Type': 'application/json; charset=utf-8' });
    response.end(json);
  } else if (request.url === '/api/events') {
    response.writeHead(200, { 'Content-Type': 'text/event-stream', 'Cache-Control': 'no-cache' });
    response.write(`data: ${'x'.repeat(2048)}\n\n`);
    streamReleased.then(() => response.end('data: done\n\n'));
  } else {
    response.writeHead(204);
    response.end();
  }
});
let nginx;
let diagnostics = '';
let exited;
let exitPromise;
let primaryFailure;
let reservation;
const deadline = AbortSignal.timeout(60_000);

function get(port, pathname, headers = {}) {
  return new Promise((resolve, reject) => {
    const request = https.get({ host: '127.0.0.1', port, path: pathname, headers, rejectUnauthorized: false, signal: deadline }, async response => {
      const chunks = [];
      try {
        for await (const chunk of response) chunks.push(chunk);
        resolve({ status: response.statusCode, headers: response.headers, body: Buffer.concat(chunks) });
      } catch (error) { reject(error); }
    });
    request.once('error', reject);
  });
}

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
  const certificate = path.join(temporary, 'tls.crt');
  const certificateKey = path.join(temporary, 'tls.key');
  const generated = spawnSync('openssl', ['req', '-x509', '-newkey', 'ec', '-pkeyopt', 'ec_paramgen_curve:prime256v1', '-nodes',
    '-subj', '/CN=localhost', '-days', '1', '-keyout', certificateKey, '-out', certificate], { encoding: 'utf8' });
  assert.equal(generated.status, 0, generated.stderr);
  const activeTls = path.join(temporary, 'tls-active.conf');
  await writeFile(activeTls, `ssl_certificate ${certificate};\nssl_certificate_key ${certificateKey};\n`);
  const configuration = source
    .replace('listen 80;', '')
    .replace('listen 8443 ssl;', `listen 127.0.0.1:${port} ssl;`)
    .replace('/run/harness-tls/tls-active.conf', activeTls)
    .replaceAll('http://server:8080', `http://127.0.0.1:${upstream.address().port}`)
    .replace('/run/harness-proxy-key.conf', proxyKeyConfiguration)
    .replaceAll('/etc/nginx/snippets/harness-security-headers.conf', path.join(repository, 'deploy/nginx-security-headers.conf'))
    .replace('/usr/share/nginx/html', html);
  assert.ok(configuration.includes(`listen 127.0.0.1:${port} ssl;`));
  const configPath = path.join(temporary, 'nginx.conf');
  await writeFile(configPath, `daemon off;\nmaster_process off;\npid ${temporary}/nginx.pid;\n` +
    `error_log stderr;\nevents { worker_connections 32; }\nhttp { access_log off; include ${'/etc/nginx/mime.types'}; ` +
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
  let ready = false;
  for (let attempt = 0; attempt < 100 && !ready; attempt++) {
    if (exited) throw new Error(`NGINX fixture failed: ${JSON.stringify(exited)}\n${diagnostics}`);
    try { ready = (await get(port, '/index.html')).status === 200; }
    catch (error) { if (deadline.aborted) throw error; }
    if (!ready) await delay(20, undefined, { signal: deadline });
  }
  assert.ok(ready, 'NGINX did not become ready');

  // Hashed assets: the build's precompressed bytes, still immutable and Vary-tagged.
  const asset = await get(port, '/assets/app-fixture.js', { 'Accept-Encoding': 'gzip' });
  assert.equal(asset.status, 200);
  assert.equal(asset.headers['content-encoding'], 'gzip');
  assert.deepEqual(asset.body, precompressed, 'gzip_static must serve the build-time file');
  assert.match(asset.headers['cache-control'], /immutable/);
  assert.match(asset.headers.vary ?? '', /Accept-Encoding/);
  assert.ok(asset.headers['content-security-policy'], 'security headers must survive compression');
  const identity = await get(port, '/assets/app-fixture.js');
  assert.equal(identity.headers['content-encoding'], undefined);
  assert.match(identity.headers.vary ?? '', /Accept-Encoding/);
  assert.equal(identity.body.toString('utf8'), script);

  // A browser that takes Brotli gets the build's Brotli copy, under the same address and with the asset's own type; a
  // file without a copy comes as it is.
  const smaller = await get(port, '/assets/app-fixture.js', { 'Accept-Encoding': 'gzip, deflate, br, zstd' });
  assert.equal(smaller.headers['content-encoding'], 'br');
  assert.deepEqual(smaller.body, brotli);
  assert.equal(smaller.headers['content-type'], asset.headers['content-type']);
  assert.match(smaller.headers['cache-control'], /immutable/);
  assert.equal(smaller.headers.vary, 'Accept-Encoding');
  assert.ok(smaller.headers['content-security-policy']);
  const font = await get(port, '/assets/font-fixture.woff2', { 'Accept-Encoding': 'gzip, deflate, br, zstd' });
  assert.equal(font.status, 200);
  assert.equal(font.headers['content-encoding'], undefined);
  const missing = await get(port, '/assets/missing.js', { 'Accept-Encoding': 'br' });
  assert.equal(missing.status, 404);
  // Asked for during a rollout, it exists a moment later: no browser may keep the refusal.
  assert.equal(missing.headers['cache-control'], undefined);
  assert.equal((await get(port, '/assets/app-fixture.js', { 'Accept-Encoding': 'gzip, br;q=0' })).headers['content-encoding'], 'gzip');

  // Proxied API JSON is compressed on the fly and decodes to the exact upstream body.
  const rows = await get(port, '/api/rows', { 'Accept-Encoding': 'gzip' });
  assert.equal(rows.headers['content-encoding'], 'gzip');
  assert.equal(gunzipSync(rows.body).toString('utf8'), json);
  assert.ok(rows.body.length * 3 < Buffer.byteLength(json), 'JSON should compress well');

  // SSE stays uncompressed and incremental: the first frame arrives before the stream ends.
  await new Promise((resolve, reject) => {
    const request = https.get({ host: '127.0.0.1', port, path: '/api/events', headers: { 'Accept-Encoding': 'gzip' }, rejectUnauthorized: false, signal: deadline },
      response => {
        try {
          assert.equal(response.headers['content-encoding'], undefined, 'text/event-stream must not be compressed');
          let text = '';
          let released = false;
          response.setEncoding('utf8');
          response.on('data', chunk => {
            text += chunk;
            if (!released && text.includes('\n\n')) { released = true; releaseStream(); }
          });
          response.once('end', () => {
            try { assert.ok(released, 'first SSE frame was not delivered before the stream ended'); assert.match(text, /data: done/); resolve(); }
            catch (error) { reject(error); }
          });
        } catch (error) { reject(error); }
      });
    request.once('error', reject);
  });
  // Strict-Transport-Security on every TLS response, pages, assets, API and errors alike: one year, and no
  // includeSubDomains or preload, because other services may live under the same parent domain.
  // scripts/test-web-proxy-key.mjs checks that port 80 never sends it.
  for (const target of ['/', '/index.html', '/assets/app-fixture.js', '/api/rows', '/api/no-content', '/nginx-health',
    '/api/companion/connect', '/missing-page'])
    assert.equal((await get(port, target)).headers['strict-transport-security'], 'max-age=31536000', target);
  assert.equal(exited, undefined, 'NGINX exited during the test');
  console.log('Web compression: precompressed assets, gzipped API JSON and uncompressed incremental SSE passed; ' +
    'every TLS response carries HSTS.');
} catch (failure) { primaryFailure = failure; releaseStream(); }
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
  if (failures.length) throw new AggregateError(failures, 'Web compression verification or owned cleanup failed');
}
