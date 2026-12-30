// Node 24, repository-root cwd; requires a local Docker engine and OpenSSL. Runs the checked-in
// companion proxy (configuration, key script and certificate watcher) in the pinned nginx image, as
// the image's entrypoint runs them, read-only and unprivileged like the Deployment. Verifies the
// reverse proxy contract (docs/companion.md#the-companion-proxy): rejected handshakes before a
// certificate exists, optional client verification, replaced identity headers, and a real WebSocket
// staying open and exchanging frames across nginx -s reload, certificate renewal and a bad bundle. Then
// the web configuration's browser TLS listener: no client certificates, and a truthful $scheme.
// Uses only an ephemeral container, loopback ports and an owned temporary directory.
import assert from 'node:assert/strict';
import { execFileSync, spawn, spawnSync } from 'node:child_process';
import crypto from 'node:crypto';
import { once } from 'node:events';
import { chmod, cp, mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import http from 'node:http';
import net from 'node:net';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import tls from 'node:tls';
import { fileURLToPath } from 'node:url';

const repository = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const image = process.env.HARNESS_TEST_NGINX_IMAGE || 'nginx:1.31.11-alpine';
const hostname = 'harness-companion.example.test';
const companionKey = 'Ck_' + 'abcdefghijklmnopqrstuvwxyz0123456789ABCDEF';
const deviceId = '2f1cf9b8-1d15-4ef1-b5bb-4d1f6e1a3a1c';
const temporary = await mkdtemp(path.join(tmpdir(), 'harness-companion-proxy-'));
await chmod(temporary, 0o755);
const pki = path.join(temporary, 'pki');
const sourceDir = path.join(temporary, 'source');
const bundleDir = path.join(temporary, 'bundle');
const container = `harness-companion-proxy-test-${process.pid}`;
const openssl = (...args) => execFileSync('openssl', args, { cwd: pki, stdio: ['ignore', 'pipe', 'pipe'] });
const docker = (...args) => spawnSync('docker', args, { encoding: 'utf8' });
const results = [];
const check = (name, value = true) => { assert.ok(value, name); results.push(name); };

function ca(name, subject, issuer, extra = 'basicConstraints=critical,CA:TRUE\nkeyUsage=critical,keyCertSign,cRLSign,digitalSignature\n') {
  openssl('ecparam', '-name', 'prime256v1', '-genkey', '-noout', '-out', `${name}.key`);
  if (!issuer) {
    return writeFile(path.join(pki, `${name}.ext`), extra).then(() =>
      openssl('req', '-new', '-x509', '-key', `${name}.key`, '-subj', subject, '-days', '3650', '-out', `${name}.pem`,
        '-addext', 'basicConstraints=critical,CA:TRUE', '-addext', 'keyUsage=critical,keyCertSign,cRLSign,digitalSignature'));
  }
  return signed(name, subject, issuer, extra, false);
}

async function signed(name, subject, issuer, extensions, generate = true) {
  if (generate) openssl('ecparam', '-name', 'prime256v1', '-genkey', '-noout', '-out', `${name}.key`);
  await writeFile(path.join(pki, `${name}.ext`), extensions);
  openssl('req', '-new', '-key', `${name}.key`, '-subj', subject, '-out', `${name}.csr`);
  openssl('x509', '-req', '-in', `${name}.csr`, '-CA', `${issuer}.pem`, '-CAkey', `${issuer}.key`, '-CAcreateserial',
    '-days', '30', '-sha256', '-extfile', `${name}.ext`, '-out', `${name}.pem`);
}

const serverExtensions = `subjectAltName=DNS:${hostname}\nextendedKeyUsage=serverAuth\nkeyUsage=critical,digitalSignature\nbasicConstraints=critical,CA:FALSE\n`;
const clientExtensions = `subjectAltName=URI:urn:uuid:${deviceId}\nextendedKeyUsage=clientAuth\nkeyUsage=critical,digitalSignature\nbasicConstraints=critical,CA:FALSE\n`;

async function installLeaf(name) {
  await cp(path.join(pki, `${name}.pem`), path.join(sourceDir, 'tls.crt'));
  await cp(path.join(pki, `${name}.key`), path.join(sourceDir, 'tls.key'));
  await chmod(path.join(sourceDir, 'tls.key'), 0o644);
}

const seen = [];
const upstream = http.createServer((request, response) => {
  seen.push({ url: request.url, headers: request.headers });
  request.resume();
  request.once('end', () => {
    response.writeHead(200, { 'Content-Type': 'application/json' });
    response.end('{"ok":true}');
  });
});
// The server end of a WebSocket: enough of RFC 6455 to echo masked text frames.
upstream.on('upgrade', (request, socket) => {
  seen.push({ url: request.url, headers: request.headers, upgrade: true });
  const accept = crypto.createHash('sha1').update(`${request.headers['sec-websocket-key']}258EAFA5-E914-47DA-95CA-C5AB0DC85B11`).digest('base64');
  socket.write(`HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: ${accept}\r\n\r\n`);
  let buffered = Buffer.alloc(0);
  socket.on('data', chunk => {
    buffered = Buffer.concat([buffered, chunk]);
    while (buffered.length >= 6) {
      const length = buffered[1] & 0x7f;
      assert.ok(length < 126);
      if (buffered.length < 6 + length) break;
      const mask = buffered.subarray(2, 6);
      const payload = Buffer.from(buffered.subarray(6, 6 + length).map((byte, index) => byte ^ mask[index % 4]));
      socket.write(Buffer.concat([Buffer.from([0x81, length]), payload]));
      buffered = buffered.subarray(6 + length);
    }
  });
  socket.on('error', () => {});
});

function connect(port, options = {}) {
  return new Promise((resolve, reject) => {
    const socket = tls.connect({
      host: '127.0.0.1', port, servername: hostname, rejectUnauthorized: true, minVersion: 'TLSv1.3', ...options
    });
    socket.once('secureConnect', () => resolve(socket));
    socket.once('error', reject);
  });
}

async function serverSerial(port, trust) {
  const socket = await connect(port, { ca: trust });
  const serial = socket.getPeerCertificate().serialNumber;
  socket.destroy();
  return serial;
}

// One request over a fresh TLS connection, with raw header control: its status and body.
async function exchange(port, trust, method, target, headers = [], options = {}, body = '') {
  const socket = await connect(port, { ca: trust, ...options });
  socket.write(`${method} ${target} HTTP/1.1\r\nHost: ${hostname}\r\nConnection: close\r\n` +
    (body ? `Content-Length: ${body.length}\r\n` : '') + headers.map(line => `${line}\r\n`).join('') + '\r\n' + body);
  const chunks = [];
  try { for await (const chunk of socket) chunks.push(chunk); }
  catch (failure) { if (!chunks.length) throw failure; }
  const text = Buffer.concat(chunks).toString('latin1');
  return { status: Number(text.match(/^HTTP\/1\.1 (\d{3})/)?.[1]), body: text.slice(text.indexOf('\r\n\r\n') + 4) };
}

async function request(...args) {
  return (await exchange(...args)).status;
}

class WebSocketClient {
  constructor(socket) { this.socket = socket; this.received = []; this.closed = false; this.buffer = Buffer.alloc(0); }
  static async open(port, trust, options, target = '/api/companion/connect') {
    const socket = await connect(port, { ca: trust, ...options });
    const key = crypto.randomBytes(16).toString('base64');
    socket.write(`GET ${target} HTTP/1.1\r\nHost: ${hostname}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n` +
      `Sec-WebSocket-Key: ${key}\r\nSec-WebSocket-Version: 13\r\n\r\n`);
    const client = new WebSocketClient(socket);
    await new Promise((resolve, reject) => {
      let head = Buffer.alloc(0);
      const onData = chunk => {
        head = Buffer.concat([head, chunk]);
        const end = head.indexOf('\r\n\r\n');
        if (end < 0) return;
        socket.off('data', onData);
        const status = head.toString('latin1').match(/^HTTP\/1\.1 (\d{3})/)?.[1];
        if (status !== '101') return reject(new Error(`upgrade answered ${status}`));
        client.buffer = head.subarray(end + 4);
        socket.on('data', more => client.onData(more));
        client.onData(Buffer.alloc(0));
        resolve();
      };
      socket.on('data', onData);
      socket.once('error', reject);
    });
    socket.on('close', () => { client.closed = true; });
    socket.on('error', () => { client.closed = true; });
    return client;
  }
  onData(chunk) {
    this.buffer = Buffer.concat([this.buffer, chunk]);
    while (this.buffer.length >= 2) {
      const length = this.buffer[1] & 0x7f;
      if (this.buffer.length < 2 + length) break;
      this.received.push(this.buffer.subarray(2, 2 + length).toString());
      this.buffer = this.buffer.subarray(2 + length);
    }
  }
  send(text) {
    const payload = Buffer.from(text);
    const mask = crypto.randomBytes(4);
    this.socket.write(Buffer.concat([Buffer.from([0x81, 0x80 | payload.length]), mask, payload.map((byte, index) => byte ^ mask[index % 4])]));
  }
  // A full round trip through the proxy: the proof the connection is still working.
  async echo(text, timeoutMilliseconds = 5000) {
    assert.equal(this.closed, false, 'the WebSocket closed');
    this.send(text);
    const deadline = Date.now() + timeoutMilliseconds;
    while (!this.received.includes(text)) {
      assert.equal(this.closed, false, 'the WebSocket closed while waiting for an echo');
      assert.ok(Date.now() < deadline, `no echo for ${text}`);
      await delay(10);
    }
  }
}

let containerStarted = false;
let primaryFailure;
try {
  assert.equal(docker('version', '--format', '{{.Server.Version}}').status, 0, 'a local Docker engine is required');
  await mkdir(pki);
  await mkdir(sourceDir);
  await mkdir(bundleDir);
  await chmod(sourceDir, 0o755);
  await chmod(bundleDir, 0o755);

  await ca('root', '/CN=Proof Root');
  await ca('foreign', '/CN=Foreign Root');
  await signed('device-ca', '/CN=Proof Device CA', 'root', 'basicConstraints=critical,CA:TRUE\nkeyUsage=critical,keyCertSign,cRLSign,digitalSignature\n');
  await signed('device', `/CN=harness-device-${deviceId}`, 'device-ca', clientExtensions);
  await signed('foreign-device', `/CN=harness-device-${deviceId}`, 'foreign', clientExtensions);
  await signed('server-1', '/CN=server', 'root', serverExtensions);
  await signed('server-2', '/CN=server', 'root', serverExtensions);
  const trust = await readFile(path.join(pki, 'root.pem'));
  const deviceChain = Buffer.concat([await readFile(path.join(pki, 'device.pem')), await readFile(path.join(pki, 'device-ca.pem'))]);
  const device = { cert: deviceChain, key: await readFile(path.join(pki, 'device.key')) };
  const foreignDevice = { cert: await readFile(path.join(pki, 'foreign-device.pem')), key: await readFile(path.join(pki, 'foreign-device.key')) };

  upstream.listen(0, '0.0.0.0');
  await once(upstream, 'listening');
  const upstreamPort = upstream.address().port;

  // The image's main configuration, changed exactly as web/Dockerfile changes it.
  const mainConfig = execFileSync('docker', ['run', '--rm', image, 'cat', '/etc/nginx/nginx.conf'], { encoding: 'utf8' })
    .replace(/^user .*$/m, '').replace('/etc/nginx/conf.d/*.conf', '/etc/nginx/companion/*.conf');
  assert.ok(mainConfig.includes('/etc/nginx/companion/*.conf'));
  await writeFile(path.join(temporary, 'nginx-companion.conf'), mainConfig);
  const proxyConfig = (await readFile(path.join(repository, 'deploy/nginx-companion.conf'), 'utf8'))
    .replace('http://server:8080', `http://host.docker.internal:${upstreamPort}`);
  await mkdir(path.join(temporary, 'companion'));
  await writeFile(path.join(temporary, 'companion/default.conf'), proxyConfig);
  await mkdir(path.join(temporary, 'entrypoint'));
  await cp(path.join(repository, 'deploy/nginx-proxy-key.sh'), path.join(temporary, 'entrypoint/15-harness-proxy-key.sh'));
  await cp(path.join(repository, 'deploy/nginx-tls-watcher.sh'), path.join(temporary, 'entrypoint/16-harness-tls-watcher.sh'));
  await chmod(path.join(temporary, 'entrypoint/15-harness-proxy-key.sh'), 0o755);
  await chmod(path.join(temporary, 'entrypoint/16-harness-tls-watcher.sh'), 0o755);
  await chmod(path.join(temporary, 'nginx-companion.conf'), 0o644);

  const started = docker('run', '-d', '--name', container, '--read-only', '--user', '101:101', '--add-host', 'host.docker.internal:host-gateway',
    '--tmpfs', '/run:rw,uid=101,gid=101,mode=0770', '--tmpfs', '/var/cache/nginx:rw,uid=101,gid=101,mode=0770',
    '-e', `HARNESS_COMPANION_PROXY_KEY=${companionKey}`,
    '-e', 'HARNESS_PROXY_KEY_VARIABLE=HARNESS_COMPANION_PROXY_KEY',
    '-e', 'HARNESS_PROXY_KEY_HEADER=X-Harness-Companion-Proxy-Key',
    '-e', 'HARNESS_PROXY_KEY_OUTPUT=/run/harness-companion-key.conf',
    '-e', 'HARNESS_NGINX_CONF=/etc/nginx/nginx-companion.conf',
    '-e', 'HARNESS_TLS_CLIENT_AUTH=1',
    '-e', 'HARNESS_TLS_WATCH_SECONDS=1',
    '-v', `${sourceDir}:/var/run/harness-tls-source:ro`,
    '-v', `${bundleDir}:/var/run/harness-trust-bundle:ro`,
    '-v', `${path.join(temporary, 'nginx-companion.conf')}:/etc/nginx/nginx-companion.conf:ro`,
    '-v', `${path.join(temporary, 'companion/default.conf')}:/etc/nginx/companion/default.conf:ro`,
    '-v', `${path.join(temporary, 'entrypoint/15-harness-proxy-key.sh')}:/docker-entrypoint.d/15-harness-proxy-key.sh:ro`,
    '-v', `${path.join(temporary, 'entrypoint/16-harness-tls-watcher.sh')}:/docker-entrypoint.d/16-harness-tls-watcher.sh:ro`,
    '-p', '127.0.0.1::8443', '-p', '127.0.0.1::8081',
    image, 'nginx', '-c', '/etc/nginx/nginx-companion.conf', '-g', 'daemon off;');
  assert.equal(started.status, 0, started.stderr);
  containerStarted = true;
  const port = internal => Number(docker('port', container, `${internal}/tcp`).stdout.trim().split(':').pop());
  await delay(500);
  const tlsPort = port(8443);
  const healthPort = port(8081);

  const healthy = async () => {
    const response = await fetch(`http://127.0.0.1:${healthPort}/healthz`).catch(() => null);
    return response?.status === 200;
  };
  for (let attempt = 0; attempt < 200 && !(await healthy()); attempt++) await delay(50);
  const logs = () => { const result = docker('logs', container); return result.stdout + result.stderr; };
  assert.ok(await healthy(), `the proxy did not start: ${logs()}`);
  check('the Pod is healthy before any certificate exists');

  await assert.rejects(connect(tlsPort, { ca: trust }), 'a handshake must be rejected before a certificate exists');
  check('the TLS port rejects handshakes before a certificate exists');

  await writeFile(path.join(bundleDir, 'client-roots.pem'), trust);
  await installLeaf('server-1');
  const waitForSerial = async (expected) => {
    for (let attempt = 0; attempt < 200; attempt++) {
      try { if (await serverSerial(tlsPort, trust) === expected) return true; }
      catch { /* Not yet reloaded. */ }
      await delay(100);
    }
    return false;
  };
  const serial1 = execFileSync('openssl', ['x509', '-in', path.join(pki, 'server-1.pem'), '-noout', '-serial'], { encoding: 'utf8' }).trim().split('=')[1];
  const serial2 = execFileSync('openssl', ['x509', '-in', path.join(pki, 'server-2.pem'), '-noout', '-serial'], { encoding: 'utf8' }).trim().split('=')[1];
  assert.ok(await waitForSerial(serial1), `the watcher did not load the first certificate: ${logs()}`);
  check('the watcher loads the first certificate and serves it');

  const forged = ['X-Harness-Client-Verify: SUCCESS', 'X-Harness-Client-Cert: forged', 'X-Harness-Proxy-Key: owner-key-forged',
    'X-Harness-Companion-Proxy-Key: forged'];
  assert.equal(await request(tlsPort, trust, 'POST', '/api/companion/enroll', forged, {}, '{}'), 200);
  let last = seen.at(-1);
  assert.equal(last.headers['x-harness-client-verify'], 'NONE');
  assert.equal(last.headers['x-harness-client-cert'], undefined);
  assert.equal(last.headers['x-harness-companion-proxy-key'], companionKey);
  assert.equal(last.headers['x-harness-proxy-key'], undefined);
  assert.equal(last.headers.host, hostname);
  check('no client certificate gives NONE, forged identity is replaced, the owner key is stripped, the companion key is added');

  assert.equal(await request(tlsPort, trust, 'GET', '/api/companion/trust', forged, device), 200);
  last = seen.at(-1);
  assert.equal(last.headers['x-harness-client-verify'], 'SUCCESS');
  const forwarded = decodeURIComponent(last.headers['x-harness-client-cert']);
  assert.equal(new crypto.X509Certificate(forwarded).subject.includes(deviceId), true);
  assert.equal((forwarded.match(/BEGIN CERTIFICATE/g) ?? []).length, 1, 'exactly the leaf is forwarded');
  check('a device leaf with its chain verifies and exactly that leaf is forwarded');

  assert.equal(await request(tlsPort, trust, 'GET', '/api/companion/trust', [], foreignDevice), 400);
  const before = seen.length;
  check('a foreign certificate is refused by the proxy');
  for (const target of ['/api/me', '/', '/API/companion/trust', '/api/Companion/connect', '/api/companion'])
    assert.equal(await request(tlsPort, trust, 'GET', target), 404, target);
  assert.equal(seen.length, before, 'a path outside /api/companion/ reached the server');
  check('only the /api/companion/ prefix is proxied');
  assert.equal(await request(tlsPort, trust, 'POST', '/api/companion/enroll', [], {}, 'x'.repeat(257 * 1024)), 413);
  check('bodies above 256 KiB are refused');
  await assert.rejects(connect(tlsPort, { ca: trust, maxVersion: 'TLSv1.2', minVersion: 'TLSv1.2' }));
  check('only TLS 1.3 is accepted');

  // Unauthenticated renewal challenges: a burst of 4 after the first, then 4 a minute from one address,
  // in any case or encoding the server routes, refused in the companion's own error body.
  const challenge = target => exchange(tlsPort, trust, 'POST', target, ['Content-Type: application/json'], {}, '{}');
  const reached = seen.length;
  for (let index = 0; index < 5; index++) assert.equal((await challenge('/api/companion/certificate-challenges')).status, 200, `challenge ${index}`);
  const limited = await challenge('/api/companion/Certificate-Challenges/');
  assert.equal(limited.status, 429);
  assert.deepEqual(JSON.parse(limited.body), { code: 'overload', message: 'Too many renewal challenges from this address.', retryable: true, retry_after_seconds: 60 });
  assert.equal((await challenge('/api/companion/certificate%2Dchallenges')).status, 429);
  assert.equal(seen.length, reached + 5, 'a limited challenge reached the server');
  assert.equal(await request(tlsPort, trust, 'POST', '/api/companion/certificate-renewals', [], {}, '{}'), 200);
  assert.equal(await request(tlsPort, trust, 'POST', '/api/companion/enroll', [], {}, '{}'), 200);
  check('renewal challenges are limited per address, in the companion error body, and nothing else is');

  // The proof that was still open: a real WebSocket through the real configuration.
  const webSocket = await WebSocketClient.open(tlsPort, trust, device);
  last = seen.at(-1);
  assert.equal(last.upgrade, true);
  assert.equal(last.headers['x-harness-client-verify'], 'SUCCESS');
  await webSocket.echo('before-any-reload');
  check('a WebSocket upgrades with the verified identity');

  let beat = 0;
  const heartbeat = setInterval(() => { if (!webSocket.closed) webSocket.send(`beat-${beat++}`); }, 100);
  for (let reload = 0; reload < 5; reload++) {
    const reloaded = docker('exec', container, 'nginx', '-c', '/etc/nginx/nginx-companion.conf', '-s', 'reload');
    assert.equal(reloaded.status, 0, reloaded.stderr);
    await delay(300);
    await webSocket.echo(`after-reload-${reload}`);
  }
  check('the WebSocket stays open and exchanges frames across five nginx -s reload');

  await installLeaf('server-2');
  assert.ok(await waitForSerial(serial2), `the watcher did not load the renewal: ${logs()}`);
  await webSocket.echo('after-renewal');
  check('a renewed certificate is loaded automatically and the established WebSocket continues');
  const second = await WebSocketClient.open(tlsPort, trust, device);
  await second.echo('new-socket-after-renewal');
  check('a new WebSocket works after the reload');

  // A bad bundle: nginx -t fails, nothing changes, and service continues.
  await writeFile(path.join(bundleDir, 'client-roots.pem'), 'not a certificate\n');
  for (let attempt = 0; attempt < 100 && !logs().includes('failed nginx -t'); attempt++) await delay(100);
  assert.ok(logs().includes('failed nginx -t'), 'the watcher did not report the bad bundle');
  assert.ok(await healthy());
  assert.equal(await request(tlsPort, trust, 'GET', '/api/companion/trust', [], device), 200);
  await webSocket.echo('after-bad-bundle');
  check('a bad bundle leaves the previous configuration serving, the Pod ready, and sockets open');
  await writeFile(path.join(bundleDir, 'client-roots.pem'), trust);

  // During a transition the proxy serves the leaf plus the cross-certificate.
  await signed('cross', '/CN=Proof Root G2', 'root', 'basicConstraints=critical,CA:TRUE\nkeyUsage=critical,keyCertSign,cRLSign,digitalSignature\n');
  await cp(path.join(pki, 'cross.pem'), path.join(bundleDir, 'cross-certificates.pem'));
  const chainLength = async () => {
    const out = spawnSync('openssl', ['s_client', '-connect', `127.0.0.1:${tlsPort}`, '-servername', hostname, '-showcerts', '-tls1_3'],
      { input: '', encoding: 'utf8', timeout: 10_000 });
    return (out.stdout.match(/BEGIN CERTIFICATE/g) ?? []).length;
  };
  let served = 0;
  for (let attempt = 0; attempt < 100 && served < 2; attempt++) { served = await chainLength(); await delay(100); }
  assert.equal(served, 2, 'the served chain must be the leaf and the cross-certificate');
  await webSocket.echo('after-cross-certificate');
  check('the served chain gains the cross-certificate through the bundle, with sockets intact');

  clearInterval(heartbeat);
  assert.equal(webSocket.closed, false);
  assert.equal((proxyConfig.match(/worker_shutdown_timeout/g) ?? []).length, 0);
  webSocket.socket.destroy();
  second.socket.destroy();
  docker('rm', '-f', container);
  containerStarted = false;

  // Milestone G: the browser listener on the web configuration, in the same image.
  const webRoot = path.join(temporary, 'web-root');
  await mkdir(webRoot);
  await writeFile(path.join(webRoot, 'index.html'), '<!doctype html>');
  await chmod(webRoot, 0o755);
  await chmod(path.join(webRoot, 'index.html'), 0o644);
  const browserSource = path.join(temporary, 'browser-source');
  await mkdir(browserSource);
  await chmod(browserSource, 0o755);
  await signed('browser', '/CN=browser', 'root', `subjectAltName=DNS:${hostname}\nextendedKeyUsage=serverAuth\nkeyUsage=critical,digitalSignature\nbasicConstraints=critical,CA:FALSE\n`);
  const webMain = execFileSync('docker', ['run', '--rm', image, 'cat', '/etc/nginx/nginx.conf'], { encoding: 'utf8' }).replace(/^user .*$/m, '');
  await writeFile(path.join(temporary, 'nginx-web.conf'), webMain);
  await chmod(path.join(temporary, 'nginx-web.conf'), 0o644);
  await writeFile(path.join(temporary, 'default.conf'), (await readFile(path.join(repository, 'deploy/nginx.conf'), 'utf8'))
    .replaceAll('http://server:8080', `http://host.docker.internal:${upstreamPort}`));
  const web = docker('run', '-d', '--name', container, '--read-only', '--user', '101:101', '--add-host', 'host.docker.internal:host-gateway',
    '--tmpfs', '/run:rw,uid=101,gid=101,mode=0770', '--tmpfs', '/var/cache/nginx:rw,uid=101,gid=101,mode=0770',
    '-e', `HARNESS_PROXY_KEY=${'o'.repeat(40)}`, '-e', 'HARNESS_TLS_WATCH_SECONDS=1',
    '-v', `${browserSource}:/var/run/harness-tls-source:ro`,
    '-v', `${bundleDir}:/var/run/harness-trust-bundle:ro`,
    '-v', `${path.join(temporary, 'nginx-web.conf')}:/etc/nginx/nginx.conf:ro`,
    '-v', `${path.join(temporary, 'default.conf')}:/etc/nginx/conf.d/default.conf:ro`,
    '-v', `${path.join(repository, 'deploy/nginx-security-headers.conf')}:/etc/nginx/snippets/harness-security-headers.conf:ro`,
    '-v', `${webRoot}:/usr/share/nginx/html:ro`,
    '-v', `${path.join(temporary, 'entrypoint/15-harness-proxy-key.sh')}:/docker-entrypoint.d/15-harness-proxy-key.sh:ro`,
    '-v', `${path.join(temporary, 'entrypoint/16-harness-tls-watcher.sh')}:/docker-entrypoint.d/16-harness-tls-watcher.sh:ro`,
    '-p', '127.0.0.1::8443', '-p', '127.0.0.1::80',
    image);
  assert.equal(web.status, 0, web.stderr);
  containerStarted = true;
  await delay(500);
  const webTls = port(8443);
  const webPlain = port(80);
  let up = false;
  for (let attempt = 0; attempt < 100 && !up; attempt++) {
    up = (await fetch(`http://127.0.0.1:${webPlain}/nginx-health`).catch(() => null))?.status === 200;
    if (!up) await delay(100);
  }
  assert.ok(up, `the web proxy did not start: ${logs()}`);
  await assert.rejects(connect(webTls, { ca: trust, minVersion: 'TLSv1.2' }));
  check('the browser listener rejects handshakes until a certificate exists, while plain HTTP answers health');
  await installBrowser();
  async function installBrowser() {
    await cp(path.join(pki, 'browser.pem'), path.join(browserSource, 'tls.crt'));
    await cp(path.join(pki, 'browser.key'), path.join(browserSource, 'tls.key'));
    await chmod(path.join(browserSource, 'tls.key'), 0o644);
  }
  const browserSerial = execFileSync('openssl', ['x509', '-in', path.join(pki, 'browser.pem'), '-noout', '-serial'], { encoding: 'utf8' }).trim().split('=')[1];
  let browserLoaded = false;
  for (let attempt = 0; attempt < 100 && !browserLoaded; attempt++) {
    try { browserLoaded = await serverSerial(webTls, trust) === browserSerial; }
    catch { await delay(100); }
  }
  assert.ok(browserLoaded, `the browser certificate was not loaded: ${logs()}`);
  check('the browser listener serves the certificate after the watcher loads it');
  const handshake = spawnSync('openssl', ['s_client', '-connect', `127.0.0.1:${webTls}`, '-servername', hostname, '-showcerts'], { input: '', encoding: 'utf8', timeout: 10_000 });
  assert.match(handshake.stdout, /No client certificate CA names sent/);
  assert.equal((handshake.stdout.match(/BEGIN CERTIFICATE/g) ?? []).length, 2, 'the leaf and the cross-certificate');
  check('the browser listener requests no client certificate and adds the cross-certificate to its chain');
  const viaTls = await request(webTls, trust, 'GET', '/api/settings', ['X-Forwarded-Proto: forged', 'X-Real-IP: 203.0.113.9', 'X-Harness-Client-Verify: SUCCESS', 'X-Harness-Client-Cert: forged']);
  assert.equal(viaTls, 200);
  last = seen.at(-1);
  assert.match(last.headers['x-real-ip'], /^\d+\.\d+\.\d+\.\d+$/);
  assert.notEqual(last.headers['x-real-ip'], '203.0.113.9');
  assert.equal(last.headers['x-forwarded-proto'], 'https');
  assert.equal(last.headers['x-harness-proxy-key'], 'o'.repeat(40));
  assert.equal(last.headers['x-harness-client-verify'], undefined);
  const viaPlain = await fetch(`http://127.0.0.1:${webPlain}/api/settings`, { headers: { 'X-Forwarded-Proto': 'https' } });
  assert.equal(viaPlain.status, 200);
  assert.equal(seen.at(-1).headers['x-forwarded-proto'], 'http');
  check('$scheme is truthful: https on the TLS listener, http on port 80, whatever the client claims');

  // While a machine starts, the upstream's name may not resolve yet, which fails nginx -t with a good certificate.
  const late = path.join(temporary, 'late');
  await mkdir(late);
  await writeFile(path.join(late, 'nginx'), `#!/bin/sh\necho "$*" >> ${late}/calls\n[ "$(wc -l < ${late}/calls)" -gt 1 ]\n`, { mode: 0o755 });
  const lateWatcher = spawn('sh', [path.join(repository, 'deploy/nginx-tls-watcher.sh')], { detached: true, stdio: 'ignore', env: { ...process.env,
    HARNESS_TLS_SOURCE_DIR: browserSource, HARNESS_TLS_BUNDLE_DIR: bundleDir, HARNESS_TLS_OUTPUT_DIR: path.join(late, 'out'),
    HARNESS_NGINX_COMMAND: path.join(late, 'nginx'), HARNESS_TLS_WATCH_SECONDS: '1' } });
  try {
    const calls = () => readFile(path.join(late, 'calls'), 'utf8').catch(() => '');
    for (let attempt = 0; attempt < 100 && !(await calls()).includes('-s reload'); attempt++) await delay(100);
    assert.match(await calls(), /-s reload/, 'a failed first check was never repeated');
    assert.match(await readFile(path.join(late, 'out/tls-active.conf'), 'utf8'), /^ssl_certificate /);
  } finally { process.kill(-lateWatcher.pid); }
  check('a first check that failed for another reason is repeated, and the certificate then served');
  check('the client address the server limits by is the connection peer, whatever the client claims');
  for (const target of ['/', '/index.html', '/assets/app.js', '/settings?tab=accounts']) {
    const plain = await new Promise((resolve, reject) => http.get({ host: '127.0.0.1', port: webPlain, path: target, headers: { Host: hostname } },
      response => { response.resume(); resolve(response); }).on('error', reject));
    assert.equal(plain.statusCode, 308, target);
    assert.equal(plain.headers.location, `https://${hostname}${target}`, target);
  }
  check('every page on port 80 redirects to HTTPS, keeping its path and query');
  for (const target of ['/api/Companion/connect', '/api/companion/connect', '/api/%43ompanion/connect'])
    assert.equal(await request(webTls, trust, 'GET', target, ['X-Harness-Client-Verify: SUCCESS']), 404, target);
  check('the companion family is 404 on the browser listener too');

  for (const line of results) console.log(`ok - ${line}`);
  console.log(`Companion proxy: ${results.length} checks passed against ${image}.`);
} catch (failure) {
  primaryFailure = failure;
  if (containerStarted) console.error(docker('logs', '--tail', '40', container).stderr);
} finally {
  if (containerStarted) docker('rm', '-f', container);
  upstream.closeAllConnections();
  upstream.close();
  await rm(temporary, { recursive: true, force: true });
}
if (primaryFailure) throw primaryFailure;
process.exit(0);
