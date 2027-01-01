import test from 'node:test';
import assert from 'node:assert/strict';
import { spawn, execFileSync } from 'node:child_process';
import { once } from 'node:events';
import crypto from 'node:crypto';
import fs from 'node:fs';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import readline from 'node:readline';
import net from 'node:net';
import vm from 'node:vm';
import { fileURLToPath } from 'node:url';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const ARCANA_BIN = path.resolve(__dirname, '../target/arcana');
const MOCK_BROKER = path.resolve(__dirname, 'mock_folio_broker.mjs');

async function startTestSite() {
  const srv = http.createServer((req, res) => {
    const html = req.url === '/two'
      ? '<html><head><title>Second page</title></head><body><h1>Second page</h1></body></html>'
      : '<!doctype html><html><head><title>Arcana fixture</title></head><body><h1>Arcana parity fixture</h1><a id="next" href="/two">Next page</a><script>console.log("site-loaded");</script></body></html>';
    res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
    res.end(html);
  });
  srv.listen(0, '127.0.0.1');
  await once(srv, 'listening');
  return {
    origin: `http://127.0.0.1:${srv.address().port}`,
    close: () => new Promise((r) => srv.close(r)),
  };
}

async function startApi(extraArgs = [], extraEnv = {}) {
  const proc = spawn(
    ARCANA_BIN,
    ['api', '--backend=folio', `--folio-broker=${MOCK_BROKER}`, '--port=0', ...extraArgs],
    {
      stdio: ['ignore', 'pipe', 'pipe'],
      env: { ...process.env, ...extraEnv },
    }
  );
  let stderr = '';
  proc.stderr.on('data', (c) => { stderr += c.toString('utf8'); });
  const rl = readline.createInterface({ input: proc.stdout });
  const ready = await new Promise((resolve, reject) => {
    const timer = setTimeout(() => reject(new Error(`Timeout waiting for ready line. stderr=${stderr}`)), 10000);
    rl.once('line', (line) => { clearTimeout(timer); resolve(JSON.parse(line)); });
    proc.once('exit', (code) => { clearTimeout(timer); reject(new Error(`Exited early (${code}). stderr=${stderr}`)); });
  });
  const req = (method, p, { token = ready.token, origin, body, rawBody, headers = {} } = {}) => {
    const hdrs = { ...headers };
    if (token !== null) hdrs['Authorization'] = `Bearer ${token}`;
    if (origin !== undefined) hdrs['Origin'] = origin;
    if (rawBody !== undefined) {
      return fetch(new URL(p, ready.endpoint), { method, headers: hdrs, body: rawBody });
    }
    if (body !== undefined) {
      hdrs['Content-Type'] = 'application/json';
      return fetch(new URL(p, ready.endpoint), { method, headers: hdrs, body: JSON.stringify(body) });
    }
    return fetch(new URL(p, ready.endpoint), { method, headers: hdrs });
  };
  const stop = async () => {
    if (proc.exitCode !== null || proc.signalCode !== null) return;
    const exited = once(proc, 'exit');
    proc.kill('SIGTERM');
    await Promise.race([exited, new Promise((r) => setTimeout(r, 3000))]);
    if (proc.exitCode === null && proc.signalCode === null) proc.kill('SIGKILL');
  };
  return { proc, ready, req, stop, getStderr: () => stderr };
}

// Minimal RFC 6455 test client over node:net
function connectWs(endpoint, pathAndQuery, token, extraHeaders = {}) {
  const u = new URL(endpoint);
  return new Promise((resolve, reject) => {
    const sock = net.createConnection({ host: u.hostname, port: Number(u.port) });
    const key = crypto.randomBytes(16).toString('base64');
    const expectedAccept = crypto.createHash('sha1').update(key + '258EAFA5-E914-47DA-95CA-C5AB0DC85B11').digest('base64');
    let buf = Buffer.alloc(0);
    let upgraded = false;
    const messages = [];
    let closedCode = null;
    const waiters = [];
    const closeWaiters = [];

    function dispatch() {
      while (buf.length >= 2) {
        const b0 = buf[0];
        const b1 = buf[1];
        const op = b0 & 0x0f;
        let plen = b1 & 0x7f;
        let pos = 2;
        if (plen === 126) {
          if (buf.length < 4) break;
          plen = buf.readUInt16BE(2);
          pos = 4;
        } else if (plen === 127) {
          if (buf.length < 10) break;
          plen = Number(buf.readBigUInt64BE(2));
          pos = 10;
        }
        if (buf.length < pos + plen) break;
        const pay = buf.subarray(pos, pos + plen);
        buf = buf.subarray(pos + plen);
        if (op === 1) {
          const text = pay.toString('utf8');
          if (waiters.length) waiters.shift()(text);
          else messages.push(text);
        } else if (op === 8) {
          closedCode = pay.length >= 2 ? pay.readUInt16BE(0) : 1005;
          while (closeWaiters.length) closeWaiters.shift()(closedCode);
        }
      }
    }

    sock.on('connect', () => {
      const lines = [`GET ${pathAndQuery} HTTP/1.1`, `Host: ${u.host}`];
      if (token !== null) lines.push(`Authorization: Bearer ${token}`);
      for (const [k, v] of Object.entries(extraHeaders)) lines.push(`${k}: ${v}`);
      lines.push('Upgrade: websocket', 'Connection: Upgrade', `Sec-WebSocket-Key: ${key}`, 'Sec-WebSocket-Version: 13', '', '');
      sock.write(lines.join('\r\n'));
    });
    sock.on('data', (chunk) => {
      buf = Buffer.concat([buf, chunk]);
      if (!upgraded) {
        const idx = buf.indexOf('\r\n\r\n');
        if (idx < 0) return;
        const hdr = buf.subarray(0, idx).toString('utf8');
        buf = buf.subarray(idx + 4);
        if (!hdr.startsWith('HTTP/1.1 101 ')) {
          sock.destroy();
          reject(new Error(`WS upgrade failed: ${hdr}`));
          return;
        }
        assert.ok(hdr.includes(`Sec-WebSocket-Accept: ${expectedAccept}`), 'Bad Sec-WebSocket-Accept');
        upgraded = true;
        resolve({
          upgradeHeaders: hdr,
          nextMessage: (ms = 5000) => {
            if (messages.length) return Promise.resolve(messages.shift());
            return new Promise((res, rej) => {
              const t = setTimeout(() => rej(new Error('WS message timeout')), ms);
              waiters.push((m) => { clearTimeout(t); res(m); });
            });
          },
          waitClose: (ms = 5000) => {
            if (closedCode !== null) return Promise.resolve(closedCode);
            return new Promise((res, rej) => {
              const t = setTimeout(() => rej(new Error('WS close timeout')), ms);
              closeWaiters.push((c) => { clearTimeout(t); res(c); });
            });
          },
          sendClose: (halfClose = false) => {
            const mask = crypto.randomBytes(4);
            const reasonBuf = Buffer.from('client done', 'utf8');
            const pay = Buffer.concat([Buffer.from([0x03, 0xe8]), reasonBuf]);
            const masked = Buffer.alloc(pay.length);
            for (let i = 0; i < pay.length; i++) masked[i] = pay[i] ^ mask[i & 3];
            const frame = Buffer.concat([Buffer.from([0x88, 0x80 | pay.length]), mask, masked]);
            if (halfClose) sock.end(frame);
            else sock.write(frame);
          },
          destroy: () => sock.destroy(),
        });
      }
      dispatch();
    });
    sock.on('error', (e) => { if (!upgraded) reject(e); });
  });
}

test('CLI: help, doctor, unknown command, fallback validation', () => {
  const help = execFileSync(ARCANA_BIN, ['--help'], { encoding: 'utf8' });
  assert.match(help, /Arcana Browser runtime/);
  assert.match(help, /doctor/);

  const doc = execFileSync(ARCANA_BIN, ['doctor'], { encoding: 'utf8', env: { ...process.env, FOLIO_CONTENT_HOST: MOCK_BROKER } });
  assert.match(doc, /Arcana default engine: folio/);
  assert.match(doc, new RegExp(MOCK_BROKER.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')));

  let unknownCode = 0;
  try { execFileSync(ARCANA_BIN, ['bogus'], { stdio: 'pipe' }); }
  catch (e) { unknownCode = e.status; assert.match(e.stderr.toString(), /Unknown command 'bogus'/); }
  assert.equal(unknownCode, 2);

  let badFbCode = 0;
  try { execFileSync(ARCANA_BIN, ['fallback', 'file:///etc/passwd'], { stdio: 'pipe' }); }
  catch (e) { badFbCode = e.status; assert.match(e.stderr.toString(), /http or https/); }
  assert.equal(badFbCode, 1);

  let badBackendCode = 0;
  try { execFileSync(ARCANA_BIN, ['api', '--backend=obscura', `--folio-broker=${MOCK_BROKER}`], { stdio: 'pipe' }); }
  catch (e) { badBackendCode = e.status; assert.match(e.stderr.toString(), /supports only the Folio backend/); }
  assert.equal(badBackendCode, 1);
});

test('CLI: FOLIO_UNSANDBOXED=1 aborts startup cleanly before emitting ready JSON', async () => {
  const proc = spawn(ARCANA_BIN, ['api', '--backend=folio', `--folio-broker=${MOCK_BROKER}`, '--port=0'], {
    env: { ...process.env, FOLIO_UNSANDBOXED: '1' },
    stdio: ['ignore', 'pipe', 'pipe'],
  });
  let out = '', err = '';
  proc.stdout.on('data', (c) => { out += c; });
  proc.stderr.on('data', (c) => { err += c; });
  const [code] = await once(proc, 'exit');
  assert.notEqual(code, 0);
  assert.equal(out, '');
  assert.match(err, /FOLIO_UNSANDBOXED disables the required content-process sandbox/);
});

test('CLI: snapshot outputs JSON with prefixed references', () => {
  const out = execFileSync(ARCANA_BIN, ['snapshot', 'about:blank', '--backend=folio', `--folio-broker=${MOCK_BROKER}`], { encoding: 'utf8' });
  const snap = JSON.parse(out);
  assert.equal(snap.url, 'about:blank');
  assert.ok(Array.isArray(snap.elements));
});

test('API: Auth, loopback Origin, health, routes, and 405 method errors', async () => {
  const api = await startApi();
  try {
    assert.equal((await api.req('GET', '/v1/health', { token: null })).status, 401);
    assert.equal((await api.req('GET', '/v1/health', { token: 'wrong' })).status, 401);
    assert.equal((await api.req('GET', '/v1/health', { origin: 'https://evil.example' })).status, 403);
    assert.equal((await api.req('GET', '/v1/health', { origin: 'http://127.0.0.1:9999' })).status, 200);
    assert.equal((await api.req('GET', '/v1/health', { origin: 'https://localhost:3000' })).status, 200);
    assert.equal((await api.req('GET', '/v1/health', { origin: 'http://[::1]:5000' })).status, 200);

    const h = await (await api.req('GET', '/v1/health')).json();
    assert.equal(h.apiVersion, 'v1');
    assert.equal(h.engine.product, 'Folio.ContentHost/native');
    assert.equal((await api.req('GET', '/v1/nope')).status, 404);
    assert.equal((await api.req('GET', '/v1/pages/missing/snapshot')).status, 404);
    assert.deepEqual(await (await api.req('GET', '/v1/tabs')).json(), []);
  } finally {
    await api.stop();
  }
});

test('API: Full offline inline-HTML lifecycle, stale refs, password redaction, evaluate fallback, find, screenshot, storage, cookies, cdp', async () => {
  const api = await startApi();
  const tmpUpload = path.join(os.tmpdir(), `arcana-up-${Date.now()}.txt`);
  fs.writeFileSync(tmpUpload, 'hello upload');
  try {
    // 1 MiB HTML limit & non-blank URL rejection
    assert.equal((await api.req('POST', '/v1/pages', { body: { html: 'a'.repeat(1048577) } })).status, 400);
    assert.equal((await api.req('POST', '/v1/pages', { body: { html: '<b>x</b>', url: 'https://example.com' } })).status, 400);

    // Oversized > 2 MiB body rejected cleanly
    assert.equal((await api.req('POST', '/v1/pages', { rawBody: 'x'.repeat(2 * 1024 * 1024 + 10) })).status, 400);

    // Create inline page with password input, button, select, file input, iframe marker
    const html = '<!doctype html><html><head><title>Folio Fixture</title></head><body>' +
      '<button id="btn">Folio sandbox fixture</button>' +
      '<input id="pw" type="password" value="hunter2">' +
      '<input id="txt" type="text" value="init">' +
      '<select id="sel"><option value="a">First</option><option value="b">Second</option></select>' +
      '<input id="up" type="file" data-mock-iframe="1">' +
      '<div data-mock-iframe="1"></div>' +
      '<script>window.fixtureCount=7;console.log("init-log");</script></body></html>';
    const createdRes = await api.req('POST', '/v1/pages', { body: { html } });
    assert.equal(createdRes.status, 201);
    const { pageId, url } = await createdRes.json();
    assert.equal(url, 'about:blank');

    // Method not allowed on valid page
    assert.equal((await api.req('PATCH', `/v1/pages/${pageId}/snapshot`)).status, 405);

    // Snapshot & password redaction & iframe ref rewriting
    const snap = await (await api.req('GET', `/v1/pages/${pageId}/snapshot`)).json();
    assert.equal(snap.title, 'Folio Fixture');
    assert.match(snap.text, /Folio sandbox fixture/);
    const btnRef = snap.elements.find((e) => e.tag === 'button' && e.name === 'Folio sandbox fixture').reference;
    const pwEl = snap.elements.find((e) => e.type === 'password');
    assert.equal(pwEl.value, '[redacted]');
    assert.equal(pwEl.sensitive, true);
    const txtRef = snap.elements.find((e) => e.type === 'text').reference;
    const selRef = snap.elements.find((e) => e.tag === 'select').reference;
    const upRef = snap.elements.find((e) => e.type === 'file').reference;
    const frameRef = snap.elements.find((e) => e.name === 'Frame Button').reference;
    assert.match(frameRef, /^f1e_/);

    // Actions
    assert.equal((await api.req('POST', `/v1/pages/${pageId}/click`, { body: { ref: frameRef } })).status, 200);
    assert.equal((await api.req('POST', `/v1/pages/${pageId}/hover`, { body: { ref: btnRef } })).status, 200);
    assert.equal((await api.req('POST', `/v1/pages/${pageId}/fill`, { body: { ref: txtRef, value: 'updated' } })).status, 200);
    assert.equal((await api.req('POST', `/v1/pages/${pageId}/select`, { body: { ref: selRef, value: 'b' } })).status, 200);
    assert.equal((await api.req('POST', `/v1/pages/${pageId}/press`, { body: { key: 'Enter' } })).status, 200);
    assert.equal((await api.req('POST', `/v1/pages/${pageId}/key`, { body: { key: 'End' } })).status, 200);
    assert.equal((await api.req('POST', `/v1/pages/${pageId}/type`, { body: { value: 'abc' } })).status, 200);
    assert.equal((await api.req('POST', `/v1/pages/${pageId}/scroll`, { body: { deltaX: 0, deltaY: 300.5 } })).status, 200);
    assert.equal((await api.req('POST', `/v1/pages/${pageId}/mouse-wheel`, { body: { deltaX: 1, deltaY: 2 } })).status, 200);
    assert.equal((await api.req('POST', `/v1/pages/${pageId}/viewport`, { body: { width: 640, height: 480 } })).status, 200);
    assert.equal((await api.req('POST', `/v1/pages/${pageId}/click-at`, { body: { x: 12.5, y: 34.5, button: 'right', clickCount: 2 } })).status, 200);
    assert.equal((await api.req('POST', `/v1/pages/${pageId}/click-at`, { body: { x: 1, y: 1, button: 'invalid' } })).status, 400);
    assert.equal((await api.req('POST', `/v1/pages/${pageId}/click-at`, { body: { x: 1, y: 1, clickCount: 5 } })).status, 400);
    assert.equal((await api.req('POST', `/v1/pages/${pageId}/upload`, { body: { ref: upRef, path: tmpUpload } })).status, 200);
    assert.equal((await api.req('POST', `/v1/pages/${pageId}/route`, { body: { rules: [{ urlPattern: '*/api', action: 'fulfill' }] } })).status, 200);

    // Evaluate expression + side effect + multi-statement fallback
    const ev1 = await (await api.req('POST', `/v1/pages/${pageId}/evaluate`, { body: { expression: 'window.fixtureCount++' } })).json();
    assert.equal(ev1, 7);
    const ev2 = await (await api.req('POST', `/v1/pages/${pageId}/evaluate`, { body: { expression: 'window.fixtureCount' } })).json();
    assert.equal(ev2, 8);
    const evFallback = await (await api.req('POST', `/v1/pages/${pageId}/evaluate`, { body: { expression: 'let tmp = 20; tmp + 22;' } })).json();
    assert.equal(evFallback, '42');

    // Find
    const found = await (await api.req('POST', `/v1/pages/${pageId}/find`, { body: { value: 'sandbox' } })).json();
    assert.equal(found[0].tag, 'button');

    // Wait (selector, text, networkidle ok & timeout)
    assert.equal((await api.req('POST', `/v1/pages/${pageId}/wait`, { body: { condition: 'selector', value: 'body', timeoutMs: 1000 } })).status, 200);
    assert.equal((await api.req('POST', `/v1/pages/${pageId}/wait`, { body: { condition: 'text', value: 'sandbox', timeoutMs: 1000 } })).status, 200);
    assert.equal((await api.req('POST', `/v1/pages/${pageId}/wait`, { body: { condition: 'expression', value: 'false', timeoutMs: 120 } })).status, 408);
    assert.equal((await api.req('POST', `/v1/pages/${pageId}/wait`, { body: { condition: 'networkidle', value: '', timeoutMs: 100 } })).status, 408);
    assert.equal((await api.req('POST', `/v1/pages/${pageId}/wait`, { body: { condition: 'networkidle', value: '', timeoutMs: 2000 } })).status, 200);

    // Screenshot PNG & JPEG 501
    const shot = await api.req('GET', `/v1/pages/${pageId}/screenshot`);
    assert.equal(shot.status, 200);
    assert.equal(shot.headers.get('content-type'), 'image/png');
    const png = Buffer.from(await shot.arrayBuffer());
    assert.deepEqual([...png.subarray(0, 8)], [137, 80, 78, 71, 13, 10, 26, 10]);
    assert.equal(png.readUInt32BE(16), 640);
    assert.equal(png.readUInt32BE(20), 480);
    assert.equal((await api.req('GET', `/v1/pages/${pageId}/screenshot?format=jpeg`)).status, 501);

    // Cookies & Storage & CDP 501
    assert.equal((await api.req('PUT', `/v1/pages/${pageId}/cookies`, { body: [{ name: 'sid', value: 'ok42' }] })).status, 200);
    const ck = await (await api.req('GET', `/v1/pages/${pageId}/cookies`)).json();
    assert.equal(ck.cookies[0].value, 'ok42');
    assert.equal((await api.req('PUT', `/v1/pages/${pageId}/cookies`, { body: {} })).status, 400);

    assert.equal((await api.req('POST', `/v1/pages/${pageId}/evaluate`, { body: { expression: "localStorage.setItem('k','v')" } })).status, 200);
    const st = await (await api.req('GET', `/v1/pages/${pageId}/storage`)).json();
    assert.equal(st.localStorage.k, 'v');
    assert.deepEqual(st.cookies, []);
    assert.equal((await api.req('PUT', `/v1/pages/${pageId}/storage`, { body: { ...st, cookies: [{ name: 'a', value: 'b' }] } })).status, 501);
    assert.equal((await api.req('PUT', `/v1/pages/${pageId}/storage`, { body: { ...st, origin: 'https://wrong.example' } })).status, 400);
    assert.equal((await api.req('PUT', `/v1/pages/${pageId}/storage`, { body: st })).status, 200);
    assert.equal((await api.req('POST', `/v1/pages/${pageId}/cdp`, { body: { method: 'Page.reload' } })).status, 501);

    // Reload rotates references & resets window.fixtureCount; old ref returns 409 stale_reference!
    assert.equal((await api.req('POST', `/v1/pages/${pageId}/reload`, { body: {} })).status, 200);
    assert.equal(await (await api.req('POST', `/v1/pages/${pageId}/evaluate`, { body: { expression: 'window.fixtureCount' } })).json(), 7);
    const staleRes = await api.req('POST', `/v1/pages/${pageId}/click`, { body: { ref: btnRef } });
    assert.equal(staleRes.status, 409);
    assert.equal((await staleRes.json()).error.code, 'stale_reference');

    // Offline navigate returns 501 and retires rejected create
    assert.equal((await api.req('POST', `/v1/pages/${pageId}/navigate`, { body: { url: 'https://example.com' } })).status, 501);
    assert.equal((await api.req('POST', '/v1/pages', { body: { url: 'https://example.com' } })).status, 501);
    assert.equal((await (await api.req('GET', '/v1/tabs')).json()).length, 1);

    // Logs captured console event
    const logs = await (await api.req('GET', `/v1/pages/${pageId}/logs`)).json();
    assert.ok(logs.some((l) => l.name === 'Runtime.consoleAPICalled'));

    // Delete closes page cleanly
    assert.equal((await api.req('DELETE', `/v1/pages/${pageId}`)).status, 204);
    assert.equal((await (await api.req('GET', '/v1/tabs')).json()).length, 0);
    assert.equal((await api.req('GET', `/v1/pages/${pageId}/snapshot`)).status, 404);
  } finally {
    fs.rmSync(tmpUpload, { force: true });
    await api.stop();
  }
});

test('API: Allowed loopback navigation, history back/forward, policy_refused, and profile credentials.json', async () => {
  const site = await startTestSite();
  const prof = fs.mkdtempSync(path.join(os.tmpdir(), 'arcana-prof-'));
  fs.writeFileSync(path.join(prof, 'credentials.json'), JSON.stringify({ cookies: [{ name: 'boot', value: 'yes' }] }));
  const api = await startApi(['--allow-private-network', `--folio-allow-origin=${site.origin}`, `--profile=${prof}`]);
  try {
    // Disallowed origin refused and page retired
    const denied = await api.req('POST', '/v1/pages', { body: { url: 'https://denied.invalid/' } });
    assert.equal(denied.status, 409);
    assert.equal((await denied.json()).error.code, 'policy_refused');
    assert.equal((await (await api.req('GET', '/v1/tabs')).json()).length, 0);

    // Allowed loopback page restores credentials.json cookies
    const created = await (await api.req('POST', '/v1/pages', { body: { url: site.origin + '/' } })).json();
    const pid = created.pageId;
    const ck = await (await api.req('GET', `/v1/pages/${pid}/cookies`)).json();
    assert.equal(ck.cookies[0].name, 'boot');
    const s1 = await (await api.req('GET', `/v1/pages/${pid}/snapshot`)).json();
    assert.match(s1.text, /Arcana parity fixture/);

    assert.equal((await api.req('POST', `/v1/pages/${pid}/navigate`, { body: { url: site.origin + '/two' } })).status, 200);
    const s2 = await (await api.req('GET', `/v1/pages/${pid}/snapshot`)).json();
    assert.equal(s2.title, 'Second page');

    assert.equal((await api.req('POST', `/v1/pages/${pid}/back`, { body: {} })).status, 200);
    assert.match((await (await api.req('GET', `/v1/pages/${pid}/snapshot`)).json()).text, /Arcana parity fixture/);

    assert.equal((await api.req('POST', `/v1/pages/${pid}/forward`, { body: {} })).status, 200);
    assert.equal((await (await api.req('GET', `/v1/pages/${pid}/snapshot`)).json()).title, 'Second page');

    assert.equal((await api.req('DELETE', `/v1/pages/${pid}`)).status, 204);
  } finally {
    await api.stop();
    await site.close();
    fs.rmSync(prof, { recursive: true, force: true });
  }
});

test('API: WebSocket streaming screencast frames, idle-WS graceful shutdown, and empty event filter 400', async () => {
  const api = await startApi();
  try {
    const { pageId } = await (await api.req('POST', '/v1/pages', {
      body: { html: '<!doctype html><body data-screencast="1">live</body>' },
    })).json();

    const emptyFilterStatus = await new Promise((resolve, reject) => {
      const u = new URL(`/v1/events?pageId=${pageId}&event=`, api.ready.endpoint);
      const r = http.request({
        hostname: u.hostname,
        port: u.port,
        path: u.pathname + u.search,
        method: 'GET',
        headers: {
          Authorization: `Bearer ${api.ready.token}`,
          Upgrade: 'websocket',
          Connection: 'Upgrade',
          'Sec-WebSocket-Key': crypto.randomBytes(16).toString('base64'),
          'Sec-WebSocket-Version': '13',
        },
      }, (res) => { res.resume(); resolve(res.statusCode); });
      r.on('error', reject);
      r.end();
    });
    assert.equal(emptyFilterStatus, 400);

    const ws = await connectWs(api.ready.endpoint, `/v1/events?pageId=${pageId}&event=Page.screencastFrame`, api.ready.token);
    const msg1 = JSON.parse(await ws.nextMessage(5000));
    const msg2 = JSON.parse(await ws.nextMessage(5000));
    assert.equal(msg1.type, 'event');
    assert.equal(msg1.pageId, pageId);
    assert.equal(msg1.name, 'Page.screencastFrame');
    assert.notEqual(msg1.data.metadata.sequence, msg2.data.metadata.sequence);
    const png = Buffer.from(msg1.data.data, 'base64');
    assert.deepEqual([...png.subarray(0, 8)], [137, 80, 78, 71, 13, 10, 26, 10]);

    // Idle WS does NOT hang server shutdown
    const stopStart = Date.now();
    await api.stop();
    assert.ok(Date.now() - stopStart < 2500, 'Shutdown hung waiting on idle WS client');
    ws.destroy();
  } finally {
    await api.stop();
  }
});

test('API: WS burst overflow closes non-filtered subscriber cleanly (1011)', async () => {
  const api = await startApi();
  try {
    const { pageId } = await (await api.req('POST', '/v1/pages', {
      body: { html: '<!doctype html><body>overflow</body>' },
    })).json();
    const ws = await connectWs(api.ready.endpoint, `/v1/events?pageId=${pageId}`, api.ready.token);
    await api.req('POST', `/v1/pages/${pageId}/reload`, { body: {} });
    // Trigger 300 synchronous console events inside reload via navigate about:blank? Use evaluate loop!
    const navRes = await api.req('POST', '/v1/pages', {
      body: { html: '<!doctype html><body data-burst-events="300">b</body>' },
    });
    const p2 = (await navRes.json()).pageId;
    const ws2 = await connectWs(api.ready.endpoint, `/v1/events?pageId=${p2}`, api.ready.token);
    // Reload emits 300 events in one broker batch -> exceeds 256 cap -> server sends Close 1011
    await api.req('POST', `/v1/pages/${p2}/reload`, { body: {} });
    const code = await ws2.waitClose(5000);
    assert.equal(code, 1011);
    ws.destroy();
    ws2.destroy();
  } finally {
    await api.stop();
  }
});

test('API: Broker exit cleanup (DELETE returns 204) and --arcana-parent-pid auto-exit', async () => {
  // 1) Killing broker mid-session still allows DELETE /v1/pages/{id} -> 204 and tab removal
  const api = await startApi();
  try {
    const { pageId } = await (await api.req('POST', '/v1/pages', {
      body: { html: '<!doctype html><body>crash-test</body>' },
    })).json();
    const bpid = Number(await (await api.req('POST', `/v1/pages/${pageId}/evaluate`, {
      body: { expression: '1' },
    })).text());
    assert.equal(bpid, 1);
    // Kill broker child belonging to api.proc
    const children = execFileSync('pgrep', ['-P', String(api.proc.pid)], { encoding: 'utf8' }).trim().split(/\s+/).filter(Boolean);
    assert.ok(children.length >= 1, 'Expected at least 1 broker child');
    for (const c of children) process.kill(Number(c), 'SIGKILL');
    await new Promise((r) => setTimeout(r, 150));
    assert.equal((await api.req('DELETE', `/v1/pages/${pageId}`)).status, 204);
    assert.deepEqual(await (await api.req('GET', '/v1/tabs')).json(), []);
    assert.equal((await api.req('GET', `/v1/pages/${pageId}/snapshot`)).status, 404);
  } finally {
    await api.stop();
  }

  // 2) --arcana-parent-pid exits cleanly when parent exits
  const sleeper = spawn(process.execPath, ['-e', 'setTimeout(() => {}, 5000)']);
  const arc = spawn(
    ARCANA_BIN,
    ['api', '--backend=folio', `--folio-broker=${MOCK_BROKER}`, `--arcana-parent-pid=${sleeper.pid}`, '--port=0'],
    { stdio: ['ignore', 'pipe', 'pipe'] }
  );
  const rl = readline.createInterface({ input: arc.stdout });
  try {
    await Promise.race([
      once(rl, 'line'),
      new Promise((_, rej) => setTimeout(() => rej(new Error('Arcana ready timeout')), 5000)),
    ]);
    const arcExited = once(arc, 'exit');
    sleeper.kill('SIGKILL');
    const [arcCode] = await Promise.race([
      arcExited,
      new Promise((_, rej) => setTimeout(() => rej(new Error('Arcana did not exit after parent died')), 4000)),
    ]);
    assert.equal(arcCode, 130);
  } finally {
    if (sleeper.exitCode === null && sleeper.signalCode === null) sleeper.kill('SIGKILL');
    if (arc.exitCode === null && arc.signalCode === null) arc.kill('SIGKILL');
  }
});

test('CLI: panel prints loopback URL and auth instructions', () => {
  const defOut = execFileSync(ARCANA_BIN, ['panel'], { encoding: 'utf8' });
  assert.match(defOut, /http:\/\/127\.0\.0\.1:8765\/panel/);
  assert.match(defOut, /Bearer token/);
  assert.match(defOut, /#token=/);

  const customOut = execFileSync(ARCANA_BIN, ['panel', '--port=9421'], { encoding: 'utf8' });
  assert.match(customOut, /http:\/\/127\.0\.0\.1:9421\/panel/);
  assert.match(customOut, /arcana api --port=9421/);

  const zeroOut = execFileSync(ARCANA_BIN, ['panel', '--port=0'], { encoding: 'utf8' });
  assert.match(zeroOut, /http:\/\/127\.0\.0\.1:<PORT>\/panel/);

  let badPort = 0;
  try { execFileSync(ARCANA_BIN, ['panel', '--port=99999'], { stdio: 'pipe' }); }
  catch (e) { badPort = e.status; assert.match(e.stderr.toString(), /between 0 and 65535/); }
  assert.equal(badPort, 1);
});

test('API: GET /panel serves zero-dependency control panel with no leaked token, valid JS, and WS subprotocol auth', async () => {
  const sentinelToken = 'super-secret-panel-sentinel-token-987654';
  const api = await startApi([`--token=${sentinelToken}`]);
  try {
    // Unauthenticated GET /panel succeeds with text/html & security headers
    const res = await fetch(new URL('/panel', api.ready.endpoint));
    assert.equal(res.status, 200);
    assert.match(res.headers.get('content-type') || '', /^text\/html;\s*charset=utf-8/i);
    assert.equal(res.headers.get('cache-control'), 'no-store');
    assert.equal(res.headers.get('x-content-type-options'), 'nosniff');
    assert.equal(res.headers.get('referrer-policy'), 'no-referrer');
    assert.ok((res.headers.get('content-security-policy') || '').includes("frame-ancestors 'none'"));

    const html = await res.text();
    // MUST NEVER leak the server bearer token in unauthenticated HTML
    assert.equal(html.includes(sentinelToken), false, 'Server token leaked inside GET /panel HTML');
    assert.equal(html.includes(api.ready.token), false, 'Ready token leaked inside GET /panel HTML');

    // Control parity checks
    for (const marker of [
      "data-theme='dark'", 'themeBtn', 'tabsBar', 'newTabBtn', 'backBtn', 'fwdBtn', 'reloadBtn',
      'urlInput', 'shotImg', 'shotBtn', 'wsConnBtn', 'wsLog', 'Sec-WebSocket-Protocol',
      'snapTree', 'snapBtn', 'Click', 'Fill', 'Select', 'wsSaveBtn', 'rtSaveBtn', 'localStorage',
      'Export JSON', 'Import JSON', 'expPresetsBtn', 'impPresetsBtn', 'cdpMethod', 'cdpParams',
      'cdpSendBtn', 'Page.getLayoutMetrics', 'Runtime.evaluate', 'inspList',
    ]) {
      assert.ok(html.includes(marker), `Missing panel control/marker: ${marker}`);
    }

    // Inline script compiles cleanly with zero syntax/escaping errors
    const m = /<script>([\s\S]*?)<\/script>/.exec(html);
    assert.ok(m, 'Missing inline <script> block');
    new vm.Script(m[1], { filename: 'arcana-panel.inline.js' });

    // Non-GET on /panel -> 405; foreign Origin -> 403
    assert.equal((await fetch(new URL('/panel', api.ready.endpoint), { method: 'POST' })).status, 405);
    assert.equal((await fetch(new URL('/panel', api.ready.endpoint), { headers: { Origin: 'https://evil.example' } })).status, 403);

    // Regular HTTP endpoint still rejects subprotocol header without Authorization
    assert.equal(
      (await fetch(new URL('/v1/health', api.ready.endpoint), {
        headers: { 'Sec-WebSocket-Protocol': `arcana-v1, arcana-bearer.${sentinelToken}` },
      })).status,
      401
    );

    // Browser WS subprotocol auth: valid token upgrades & echoes arcana-v1 (not token); wrong token fails 401
    const { pageId } = await (await api.req('POST', '/v1/pages', { body: { url: 'about:blank' } })).json();
    const badStatus = await new Promise((resolve, reject) => {
      const u = new URL(`/v1/events?pageId=${pageId}`, api.ready.endpoint);
      const r = http.request({
        hostname: u.hostname,
        port: u.port,
        path: u.pathname + u.search,
        method: 'GET',
        headers: {
          Upgrade: 'websocket',
          Connection: 'Upgrade',
          'Sec-WebSocket-Key': crypto.randomBytes(16).toString('base64'),
          'Sec-WebSocket-Version': '13',
          'Sec-WebSocket-Protocol': 'arcana-v1, arcana-bearer.wrong-token',
        },
      }, (resp) => { resp.resume(); resolve(resp.statusCode); });
      r.on('error', reject);
      r.end();
    });
    assert.equal(badStatus, 401);

    const ws = await connectWs(api.ready.endpoint, `/v1/events?pageId=${pageId}`, null, {
      'Sec-WebSocket-Protocol': `arcana-v1, arcana-bearer.${sentinelToken}`,
    });
    assert.match(ws.upgradeHeaders, /(?:^|\r\n)Sec-WebSocket-Protocol:\s*arcana-v1(?:\r\n|$)/i);
    assert.equal(ws.upgradeHeaders.includes(sentinelToken), false);
    ws.sendClose(true);
    assert.equal(await ws.waitClose(3000), 1000);
    ws.destroy();
    assert.equal((await api.req('DELETE', `/v1/pages/${pageId}`)).status, 204);
  } finally {
    await api.stop();
  }
});

test('API: WebSocket live console event streaming and clean close-frame acknowledgment', async () => {
  const api = await startApi();
  try {
    const createdRes = await api.req('POST', '/v1/pages', { body: { url: 'about:blank' } });
    assert.equal(createdRes.status, 201);
    const { pageId } = await createdRes.json();

    const ws = await connectWs(api.ready.endpoint, `/v1/events?pageId=${pageId}`, api.ready.token);
    const evalRes = await api.req('POST', `/v1/pages/${pageId}/evaluate`, {
      body: { expression: "console.log('event-stream-check')" },
    });
    assert.equal(evalRes.status, 200);

    let matched = false;
    for (let i = 0; i < 20; i++) {
      const evt = JSON.parse(await ws.nextMessage(5000));
      assert.equal(evt.pageId, pageId);
      if (evt.name !== 'Runtime.consoleAPICalled') continue;
      assert.equal(evt.data.args[0].value, 'event-stream-check');
      matched = true;
      break;
    }
    assert.ok(matched, 'Did not receive Runtime.consoleAPICalled event over WebSocket');

    // Half-close (Close frame + TCP FIN, matching .NET CloseAsync/CloseOutputAsync) still receives 1000 Close ack
    ws.sendClose(true);
    assert.equal(await ws.waitClose(3000), 1000);
    ws.destroy();

    assert.equal((await api.req('DELETE', `/v1/pages/${pageId}`)).status, 204);
  } finally {
    await api.stop();
  }
});
