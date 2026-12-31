#!/usr/bin/env node
'use strict';

// Faithful mock of Folio's HeadlessContentBroker.cs stdio JSON-line protocol
// for verifying Arcana's Runelle 1.1.0 implementation end-to-end on Linux.

import fs from 'node:fs';
import http from 'node:http';
import path from 'node:path';
import readline from 'node:readline';
import vm from 'node:vm';
import zlib from 'node:zlib';

const args = process.argv.slice(2);
const isBroker = args.includes('--broker');
if (!isBroker) {
  process.stderr.write('mock_folio_broker: missing --broker\n');
  process.exit(2);
}

const allowPrivate = args.includes('--allow-private-network');
const streamEvents = args.includes('--stream-events');
const allowedOrigins = args
  .filter((a) => a.startsWith('--allow-origin='))
  .map((a) => a.slice('--allow-origin='.length));
const parentArg = args.find((a) => a.startsWith('--arcana-parent-pid='));
const parentPid = parentArg ? Number(parentArg.slice('--arcana-parent-pid='.length)) : 0;

if (parentPid > 0) {
  const timer = setInterval(() => {
    try {
      process.kill(parentPid, 0);
    } catch {
      clearInterval(timer);
      process.exit(0);
    }
  }, 100);
  timer.unref();
}

const storagePath = process.env.FOLIO_STORAGE_PATH || '';
const networkEnabled = allowedOrigins.length > 0 || allowPrivate;

// Minimal valid PNG generator (solid RGBA color of given width x height).
function makePng(width, height, r = 32, g = 96, b = 200) {
  const crcTable = makePng.crcTable || (makePng.crcTable = (() => {
    const t = new Uint32Array(256);
    for (let i = 0; i < 256; i++) {
      let c = i;
      for (let k = 0; k < 8; k++) c = (c & 1) ? (0xedb88320 ^ (c >>> 1)) : (c >>> 1);
      t[i] = c >>> 0;
    }
    return t;
  })());
  const crc32 = (buf) => {
    let c = 0xffffffff;
    for (let i = 0; i < buf.length; i++) c = crcTable[(c ^ buf[i]) & 0xff] ^ (c >>> 8);
    return (c ^ 0xffffffff) >>> 0;
  };
  const chunk = (type, data) => {
    const len = Buffer.alloc(4);
    len.writeUInt32BE(data.length, 0);
    const tbuf = Buffer.from(type, 'ascii');
    const crc = Buffer.alloc(4);
    crc.writeUInt32BE(crc32(Buffer.concat([tbuf, data])), 0);
    return Buffer.concat([len, tbuf, data, crc]);
  };
  const w = Math.max(1, Math.min(2048, width | 0));
  const h = Math.max(1, Math.min(2048, height | 0));
  const ihdr = Buffer.alloc(13);
  ihdr.writeUInt32BE(w, 0);
  ihdr.writeUInt32BE(h, 4);
  ihdr[8] = 8; // bit depth
  ihdr[9] = 2; // RGB
  const row = Buffer.alloc(1 + w * 3);
  row[0] = 0;
  for (let x = 0; x < w; x++) {
    row[1 + x * 3] = r;
    row[1 + x * 3 + 1] = g;
    row[1 + x * 3 + 2] = b;
  }
  const raw = Buffer.concat(Array.from({ length: h }, () => row));
  const idat = zlib.deflateSync(raw);
  return Buffer.concat([
    Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]),
    chunk('IHDR', ihdr),
    chunk('IDAT', idat),
    chunk('IEND', Buffer.alloc(0)),
  ]);
}

function loadPersistedLocalStorage() {
  if (!storagePath || !fs.existsSync(storagePath)) return {};
  try {
    return JSON.parse(fs.readFileSync(storagePath, 'utf8'));
  } catch {
    return {};
  }
}

function savePersistedLocalStorage(all) {
  if (!storagePath) return;
  try {
    fs.mkdirSync(path.dirname(storagePath), { recursive: true });
    fs.writeFileSync(storagePath, JSON.stringify(all), 'utf8');
  } catch { /* ignore */ }
}

const persistedLocal = loadPersistedLocalStorage();
const sessionStores = new Map();
let cookiesJar = [];
let interceptionRules = [];
let currentUrl = 'about:blank';
let currentOrigin = 'null';
let currentHtml = '';
let currentTitle = '';
let viewportWidth = 1280;
let viewportHeight = 720;
let refPrefix = 'folio-mock-e';
let elements = [];
let domById = new Map();
let refCounter = 0;
let frameTimer = null;
let frameSeq = 0;
let pageState = {};
let lastInput = { key: '', text: '', dx: 0, dy: 0, x: 0, y: 0, button: 'left', clickCount: 1, uploaded: [] };
let sandboxCtx = null;

function emit(obj) {
  process.stdout.write(JSON.stringify(obj) + '\n');
}

function stopFrameTimer() {
  if (frameTimer) {
    clearInterval(frameTimer);
    frameTimer = null;
  }
}

function isLoopbackHost(host) {
  const h = host.toLowerCase();
  return h === '127.0.0.1' || h === 'localhost' || h === '::1' || h === '[::1]';
}

function originOf(urlStr) {
  if (!urlStr || urlStr === 'about:blank') return 'null';
  try {
    const u = new URL(urlStr);
    if (u.protocol !== 'http:' && u.protocol !== 'https:') return 'null';
    return u.origin;
  } catch {
    return 'null';
  }
}

function isAllowedUrl(urlStr) {
  let u;
  try {
    u = new URL(urlStr);
  } catch {
    return false;
  }
  if (u.protocol !== 'http:' && u.protocol !== 'https:') return false;
  if (u.protocol === 'http:' && (!allowPrivate || !isLoopbackHost(u.hostname))) return false;
  if (allowedOrigins.length === 0) {
    return allowPrivate && u.protocol === 'http:' && isLoopbackHost(u.hostname);
  }
  for (const raw of allowedOrigins) {
    if (raw.toLowerCase() === 'https://*' && u.protocol === 'https:') return true;
    try {
      const p = new URL(raw);
      if (u.origin.toLowerCase() === p.origin.toLowerCase() && u.pathname.startsWith(p.pathname)) {
        return true;
      }
    } catch { /* ignore */ }
  }
  return false;
}

function decodeEntities(s) {
  return s
    .replace(/&amp;/g, '&')
    .replace(/&lt;/g, '<')
    .replace(/&gt;/g, '>')
    .replace(/&quot;/g, '"')
    .replace(/&#39;/g, "'");
}

function stripTags(html) {
  return decodeEntities(
    html
      .replace(/<script[\s\S]*?<\/script>/gi, ' ')
      .replace(/<style[\s\S]*?<\/style>/gi, ' ')
      .replace(/<[^>]+>/g, ' ')
      .replace(/\s+/g, ' ')
      .trim()
  );
}

function liveBodyText() {
  const base = stripTags(currentHtml);
  const mutated = [];
  for (const node of domById.values()) {
    if (node.dirty) mutated.push(node.textContent);
  }
  return mutated.length ? `${base} ${mutated.join(' ')}`.trim() : base;
}

function getAttr(attrStr, name) {
  const re = new RegExp(`\\b${name}\\s*=\\s*(?:"([^"]*)"|'([^']*)'|([^\\s>]+))`, 'i');
  const m = re.exec(attrStr);
  return m ? (m[1] ?? m[2] ?? m[3] ?? '') : null;
}

function parseDocument(html) {
  const titleMatch = /<title[^>]*>([\s\S]*?)<\/title>/i.exec(html);
  currentTitle = titleMatch ? decodeEntities(titleMatch[1].trim()) : '';

  const labels = new Map();
  const labelRe = /<label\b([^>]*)>([\s\S]*?)<\/label>/gi;
  let lm;
  while ((lm = labelRe.exec(html)) !== null) {
    const forId = getAttr(lm[1] || '', 'for');
    if (forId) labels.set(forId, stripTags(lm[2] || ''));
  }

  const nextDom = new Map();
  const idRe = /<([a-z][a-z0-9]*)\b([^>]*\bid\s*=[^>]*)>(?:([^<]*)<\/\1>)?/gi;
  let im;
  while ((im = idRe.exec(html)) !== null) {
    const id = getAttr(im[2] || '', 'id');
    if (!id) continue;
    nextDom.set(id, { textContent: decodeEntities((im[3] || '').trim()), dirty: false });
  }
  domById = nextDom;

  const els = [];
  const tagRe = /<(a|button|input|textarea|select)\b([^>]*)>(?:([\s\S]*?)<\/\1>)?/gi;
  let m;
  while ((m = tagRe.exec(html)) !== null) {
    const tag = m[1].toLowerCase();
    const attrs = m[2] || '';
    const inner = m[3] || '';
    const type = tag === 'input' ? (getAttr(attrs, 'type') || 'text').toLowerCase() : null;
    const isPassword = tag === 'input' && type === 'password';
    const rawVal = getAttr(attrs, 'value') || '';
    const href = tag === 'a' ? getAttr(attrs, 'href') : null;
    const id = getAttr(attrs, 'id') || '';
    const onclickAttr = getAttr(attrs, 'onclick');
    const onclick = onclickAttr ? decodeEntities(onclickAttr) : null;
    const ref = refPrefix + (++refCounter);
    const name = decodeEntities(getAttr(attrs, 'aria-label') || (id && labels.get(id)) || stripTags(inner) || rawVal || '');
    const el = {
      reference: ref,
      tag,
      role: tag === 'a' ? 'link' : tag === 'button' ? 'button' : tag === 'select' ? 'combobox' : 'textbox',
      name,
      href,
      type,
      disabled: /\bdisabled\b/i.test(attrs),
      value: isPassword && rawVal ? '[redacted]' : (rawVal || null),
      checked: type === 'checkbox' || type === 'radio' ? /\bchecked\b/i.test(attrs) : null,
      selected: null,
      sensitive: isPassword ? true : null,
      bounds: { x: 10, y: 10 + els.length * 40, width: 120.5, height: 30.25 },
      _id: id,
      _rawValue: rawVal,
      _inner: inner,
      _onclick: onclick,
    };
    els.push(el);
  }
  if (html.includes('data-mock-iframe="1"')) {
    els.push({
      reference: 'f1e-' + refPrefix + (++refCounter),
      tag: 'button',
      role: 'button',
      name: 'Frame Button',
      href: null,
      type: null,
      disabled: false,
      value: null,
      checked: null,
      selected: null,
      sensitive: null,
      bounds: { x: 50, y: 200, width: 80, height: 24 },
      _id: 'frame-btn',
      _rawValue: '',
      _inner: 'Frame Button',
      _onclick: null,
    });
  }
  elements = els;
}

function makeStorageApi(BackingObj, onChange) {
  return {
    get length() { return Object.keys(BackingObj).length; },
    key(i) { const ks = Object.keys(BackingObj); return i >= 0 && i < ks.length ? ks[i] : null; },
    getItem(k) { return Object.prototype.hasOwnProperty.call(BackingObj, String(k)) ? BackingObj[String(k)] : null; },
    setItem(k, v) { BackingObj[String(k)] = String(v); if (onChange) onChange(); },
    removeItem(k) { delete BackingObj[String(k)]; if (onChange) onChange(); },
    clear() { for (const k of Object.keys(BackingObj)) delete BackingObj[k]; if (onChange) onChange(); },
  };
}

function buildSandbox() {
  if (!persistedLocal[currentOrigin]) persistedLocal[currentOrigin] = {};
  if (!sessionStores.has(currentOrigin)) sessionStores.set(currentOrigin, {});
  const locStore = persistedLocal[currentOrigin];
  const sesStore = sessionStores.get(currentOrigin);
  pageState = {
    location: { href: currentUrl, origin: currentOrigin },
    localStorage: makeStorageApi(locStore, () => savePersistedLocalStorage(persistedLocal)),
    sessionStorage: makeStorageApi(sesStore),
    console: {
      log: (...vals) => {
        if (streamEvents) {
          emit({
            event: 'Runtime.consoleAPICalled',
            type: 'log',
            args: vals.map((v) => ({ type: typeof v, value: v })),
          });
        }
      },
    },
    document: {
      get title() { return currentTitle; },
      set title(v) { currentTitle = String(v); },
      location: { href: currentUrl, origin: currentOrigin },
      body: {
        get innerText() { return liveBodyText(); },
        get textContent() { return liveBodyText(); },
      },
      querySelector(sel) {
        if (sel === 'body') return pageState.document.body;
        if (sel.startsWith('#')) {
          const id = sel.slice(1);
          const found = elements.find((e) => e._id === id);
          if (found) return { value: found._rawValue, textContent: found.name, innerText: found.name };
          const domNode = domById.get(id);
          if (domNode) return { value: '', textContent: domNode.textContent, innerText: domNode.textContent };
          return null;
        }
        const tagFound = elements.find((e) => e.tag === sel.toLowerCase());
        return tagFound ? { value: tagFound._rawValue, textContent: tagFound.name } : null;
      },
      querySelectorAll(sel) {
        if (sel.includes('a,button,input')) {
          return elements.map((e) => ({
            tagName: e.tag.toUpperCase(),
            innerText: e.name,
            value: e._rawValue,
            getAttribute: (n) => n === 'aria-label' ? e.name : null,
          }));
        }
        return [];
      },
      getElementById(id) {
        const found = elements.find((e) => e._id === id);
        if (found) {
          return {
            get value() { return found._rawValue; },
            set value(v) { found._rawValue = String(v); found.value = found.sensitive ? '[redacted]' : found._rawValue; },
            get textContent() { return found.name; },
            set textContent(v) { found.name = String(v); },
            getBoundingClientRect() {
              const b = found.bounds;
              return { x: b.x, y: b.y, left: b.x, top: b.y, width: b.width, height: b.height };
            },
          };
        }
        const domNode = domById.get(id);
        if (domNode) {
          return {
            get textContent() { return domNode.textContent; },
            set textContent(v) { domNode.textContent = String(v); domNode.dirty = true; },
            get innerText() { return domNode.textContent; },
            set innerText(v) { domNode.textContent = String(v); domNode.dirty = true; },
            getBoundingClientRect() {
              return { x: 10, y: 10, left: 10, top: 10, width: 100, height: 20 };
            },
          };
        }
        return null;
      },
    },
  };
  pageState.window = pageState;
  pageState.lastInput = lastInput;
  sandboxCtx = vm.createContext(pageState);

  // Execute inline <script> blocks inside the sandbox
  const scriptRe = /<script\b[^>]*>([\s\S]*?)<\/script>/gi;
  let sm;
  while ((sm = scriptRe.exec(currentHtml)) !== null) {
    try {
      vm.runInContext(sm[1], sandboxCtx, { timeout: 200 });
    } catch { /* ignore fixture script errors */ }
  }
}

function startScreencastIfRequested() {
  stopFrameTimer();
  if (!streamEvents || !currentHtml.includes('data-screencast="1"')) return;
  frameTimer = setInterval(() => {
    frameSeq++;
    const png = makePng(32, 24, (frameSeq * 40) % 255, 100, 180);
    emit({
      event: 'Page.screencastFrame',
      data: png.toString('base64'),
      metadata: { width: 32, height: 24, sequence: frameSeq },
    });
  }, 60);
  frameTimer.unref();
}

function fetchHttp(urlStr) {
  return new Promise((resolve, reject) => {
    const req = http.get(urlStr, { timeout: 5000 }, (res) => {
      const chunks = [];
      res.on('data', (c) => chunks.push(c));
      res.on('end', () => resolve({ status: res.statusCode || 200, body: Buffer.concat(chunks).toString('utf8') }));
    });
    req.on('timeout', () => req.destroy(new Error('Request timed out')));
    req.on('error', reject);
  });
}

function publicSnapshot() {
  return {
    url: currentUrl,
    title: currentTitle,
    elements: elements.map(({ _id, _rawValue, _inner, _onclick, ...rest }) => rest),
    truncated: false,
    text: liveBodyText(),
    textTruncated: false,
  };
}

async function handle(msg) {
  const { id, op } = msg;
  if (op === 'hello') {
    if (process.env.FOLIO_UNSANDBOXED === '1') {
      emit({
        id,
        ok: false,
        error: {
          code: 'sandbox_bypassed',
          message: 'FOLIO_UNSANDBOXED disables the required content-process sandbox',
        },
      });
      return;
    }
    emit({
      id,
      ok: true,
      apiVersion: 'v1',
      engine: { product: 'Folio.ContentHost/native', protocol: 1 },
      sandboxed: true,
      networkEnabled,
    });
    return;
  }
  if (op === 'load') {
    currentUrl = msg.urlLabel || 'about:blank';
    currentOrigin = originOf(currentUrl);
    currentHtml = msg.html || '';
    parseDocument(currentHtml);
    buildSandbox();
    startScreencastIfRequested();
    if (streamEvents && currentHtml.includes('data-burst-events=')) {
      const bm = /data-burst-events="(\d+)"/.exec(currentHtml);
      const count = bm ? Number(bm[1]) : 0;
      for (let i = 0; i < count; i++) {
        emit({ event: 'Runtime.consoleAPICalled', seq: i, args: [{ value: 'burst-' + i }] });
      }
    }
    emit({ id, ok: true, rendered: true, displayItems: elements.length + 1, canvasCommands: 1 });
    return;
  }
  if (op === 'navigate') {
    const target = msg.url || '';
    if (!isAllowedUrl(target)) {
      emit({ id, ok: false, error: { code: 'policy_refused', message: 'Destination blocked by origin policy.' } });
      return;
    }
    if (target.startsWith('http://')) {
      try {
        const res = await fetchHttp(target);
        currentUrl = target;
        currentOrigin = originOf(target);
        currentHtml = res.body;
        parseDocument(currentHtml);
        buildSandbox();
        startScreencastIfRequested();
        emit({ id, ok: true, url: currentUrl });
      } catch (e) {
        emit({ id, ok: false, error: { code: 'navigation_failed', message: e.message } });
      }
      return;
    }
    emit({ id, ok: false, error: { code: 'navigation_failed', message: 'Offline mock does not fetch public HTTPS.' } });
    return;
  }
  if (op === 'snapshot') {
    emit({ id, ok: true, snapshot: publicSnapshot() });
    return;
  }
  if (op === 'evaluate') {
    try {
      const val = vm.runInContext(msg.expression || '', sandboxCtx, { timeout: 500 });
      emit({ id, ok: true, value: val === undefined ? null : String(val) });
    } catch (e) {
      if (e instanceof SyntaxError || (e && e.name === 'SyntaxError')) {
        emit({ id, ok: false, error: { code: 'js_error', message: `Expected ';' (line 1, col 1): ${e.message}` } });
      } else {
        emit({ id, ok: false, error: { code: 'js_error', message: e.message } });
      }
    }
    return;
  }
  if (op === 'click') {
    const el = elements.find((e) => e.reference === msg.reference);
    if (!el) {
      emit({ id, ok: false, error: { code: 'stale_reference', message: 'Element reference not found.' } });
      return;
    }
    if (el._onclick) {
      try {
        vm.runInContext(el._onclick, sandboxCtx, { timeout: 200 });
      } catch { /* ignore fixture onclick errors */ }
    }
    if (el.tag === 'a' && el.href && currentUrl.startsWith('http://')) {
      const nextUrl = new URL(el.href, currentUrl).toString();
      if (isAllowedUrl(nextUrl)) {
        const res = await fetchHttp(nextUrl);
        currentUrl = nextUrl;
        currentOrigin = originOf(nextUrl);
        currentHtml = res.body;
        parseDocument(currentHtml);
        buildSandbox();
      }
    }
    emit({ id, ok: true });
    return;
  }
  if (op === 'fill') {
    const el = elements.find((e) => e.reference === msg.reference);
    if (!el) { emit({ id, ok: false, error: { code: 'stale_reference', message: 'Missing element.' } }); return; }
    el._rawValue = String(msg.value ?? '');
    el.value = el.sensitive ? '[redacted]' : el._rawValue;
    emit({ id, ok: true });
    return;
  }
  if (op === 'select') {
    const el = elements.find((e) => e.reference === msg.reference);
    if (!el) { emit({ id, ok: false, error: { code: 'stale_reference', message: 'Missing element.' } }); return; }
    el._rawValue = String(msg.value ?? '');
    el.value = el._rawValue;
    emit({ id, ok: true });
    return;
  }
  if (op === 'hover') {
    const el = elements.find((e) => e.reference === msg.reference);
    if (!el) { emit({ id, ok: false, error: { code: 'stale_reference', message: 'Missing element.' } }); return; }
    emit({ id, ok: true });
    return;
  }
  if (op === 'upload') {
    const el = elements.find((e) => e.reference === msg.reference);
    if (!el) { emit({ id, ok: false, error: { code: 'stale_reference', message: 'Missing element.' } }); return; }
    lastInput.uploaded = msg.paths || [];
    emit({ id, ok: true });
    return;
  }
  if (op === 'press') { lastInput.key = msg.key || ''; emit({ id, ok: true }); return; }
  if (op === 'type') { lastInput.text = msg.text || ''; emit({ id, ok: true }); return; }
  if (op === 'scroll') { lastInput.dx = msg.deltaX || 0; lastInput.dy = msg.deltaY || 0; emit({ id, ok: true }); return; }
  if (op === 'viewport') { viewportWidth = msg.width || 1280; viewportHeight = msg.height || 720; emit({ id, ok: true }); return; }
  if (op === 'click-at') { lastInput.x = msg.x; lastInput.y = msg.y; lastInput.button = msg.button; lastInput.clickCount = msg.clickCount; emit({ id, ok: true }); return; }
  if (op === 'set-interception') { interceptionRules = Array.isArray(msg.rules) ? msg.rules : []; emit({ id, ok: true }); return; }
  if (op === 'get-cookies') { emit({ id, ok: true, cookies: cookiesJar }); return; }
  if (op === 'set-cookies') { cookiesJar = Array.isArray(msg.cookies) ? msg.cookies : []; emit({ id, ok: true }); return; }
  if (op === 'screenshot') {
    if (process.env.ARCANA_MOCK_BAD_PNG === '1') {
      emit({ id, ok: true, mimeType: 'image/png', data: Buffer.from('not-a-png').toString('base64') });
      return;
    }
    const png = makePng(viewportWidth, viewportHeight);
    emit({ id, ok: true, mimeType: 'image/png', data: png.toString('base64') });
    return;
  }
  if (op === 'wait-network-idle') {
    const tms = Number(msg.timeoutMs || 1000);
    if (tms < 250) {
      emit({ id, ok: false, error: { code: 'timeout', message: 'Network idle timed out.' } });
      return;
    }
    setTimeout(() => emit({ id, ok: true }), 40);
    return;
  }
  if (op === 'close') {
    stopFrameTimer();
    emit({ id, ok: true });
    process.exit(0);
  }
  emit({ id, ok: false, error: { code: 'unsupported', message: `Unknown op ${op}` } });
}

const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
rl.on('line', (line) => {
  if (!line.trim()) return;
  let msg;
  try { msg = JSON.parse(line); } catch { return; }
  handle(msg).catch((e) => emit({ id: msg.id, ok: false, error: { code: 'engine_error', message: e.message } }));
});
rl.on('close', () => {
  stopFrameTimer();
  process.exit(0);
});
