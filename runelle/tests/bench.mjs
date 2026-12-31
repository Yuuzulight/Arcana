import { spawn, execFileSync } from 'node:child_process';
import { once } from 'node:events';
import fs from 'node:fs';
import path from 'node:path';
import readline from 'node:readline';
import { performance } from 'node:perf_hooks';
import { fileURLToPath } from 'node:url';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const RUNELLE_BIN = path.resolve(__dirname, '../target/arcana');
const MOCK_BROKER = path.resolve(__dirname, 'mock_folio_broker.mjs');
const DOTNET_DLL = path.resolve(__dirname, '../../src/Arcana.Cli/bin/Release/net10.0/Arcana.Cli.dll');

const TRIALS = 7;

function median(xs) {
  const s = [...xs].sort((a, b) => a - b);
  return s[Math.floor(s.length / 2)];
}

function getRssMb(pid) {
  try {
    const status = fs.readFileSync(`/proc/${pid}/status`, 'utf8');
    const m = /VmRSS:\s+(\d+)\s+kB/.exec(status);
    return m ? Number(m[1]) / 1024 : 0;
  } catch {
    return 0;
  }
}

async function benchStartup(label, cmd, args) {
  const times = [];
  for (let i = 0; i < TRIALS; i++) {
    const t0 = performance.now();
    execFileSync(cmd, args, { stdio: 'ignore' });
    times.push(performance.now() - t0);
  }
  return { label, medianMs: median(times), trials: times.map((x) => Number(x.toFixed(2))) };
}

async function benchApi(label, cmd, args) {
  const readyTimes = [];
  let rssMb = 0;
  let healthMs = 0;
  let healthRps = 0;
  let snapMs = 0;

  for (let i = 0; i < TRIALS; i++) {
    const t0 = performance.now();
    const proc = spawn(cmd, args, { stdio: ['ignore', 'pipe', 'pipe'] });
    const rl = readline.createInterface({ input: proc.stdout });
    const line = await new Promise((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error(`${label} ready timeout`)), 15000);
      rl.once('line', (l) => { clearTimeout(timer); resolve(l); });
      proc.once('exit', (c) => { clearTimeout(timer); reject(new Error(`${label} exited ${c}`)); });
    });
    readyTimes.push(performance.now() - t0);
    const ready = JSON.parse(line);
    if (i === TRIALS - 1) {
      const hdr = { Authorization: `Bearer ${ready.token}`, 'Content-Type': 'application/json' };
      const cRes = await fetch(new URL('/v1/pages', ready.endpoint), {
        method: 'POST', headers: hdr,
        body: JSON.stringify({ html: '<!doctype html><title>Bench</title><body><button>Go</button><p>Hello</p></body>' }),
      });
      const { pageId } = await cRes.json();

      // Warmup
      for (let w = 0; w < 10; w++) await fetch(new URL('/v1/health', ready.endpoint), { headers: hdr });
      const nHealth = 100;
      const ht0 = performance.now();
      for (let k = 0; k < nHealth; k++) {
        const r = await fetch(new URL('/v1/health', ready.endpoint), { headers: hdr });
        await r.arrayBuffer();
      }
      const hTotal = performance.now() - ht0;
      healthMs = hTotal / nHealth;
      healthRps = (nHealth / hTotal) * 1000;

      const nSnap = 50;
      const st0 = performance.now();
      for (let k = 0; k < nSnap; k++) {
        const r = await fetch(new URL(`/v1/pages/${pageId}/snapshot`, ready.endpoint), { headers: hdr });
        await r.arrayBuffer();
      }
      snapMs = (performance.now() - st0) / nSnap;
      rssMb = getRssMb(proc.pid);

      await fetch(new URL(`/v1/pages/${pageId}`, ready.endpoint), { method: 'DELETE', headers: hdr });
    }
    const ex = once(proc, 'exit');
    proc.kill('SIGTERM');
    await Promise.race([ex, new Promise((r) => setTimeout(r, 3000))]);
    if (proc.exitCode === null && proc.signalCode === null) proc.kill('SIGKILL');
  }
  return {
    label,
    readyMedianMs: Number(median(readyTimes).toFixed(2)),
    rssMb: Number(rssMb.toFixed(2)),
    healthMsPerReq: Number(healthMs.toFixed(3)),
    healthRps: Number(healthRps.toFixed(1)),
    snapshotMsPerReq: Number(snapMs.toFixed(3)),
  };
}

const runelleSize = fs.statSync(RUNELLE_BIN).size;
const dotnetDllSize = fs.statSync(DOTNET_DLL).size + fs.statSync(path.resolve(path.dirname(DOTNET_DLL), 'Arcana.Runtime.dll')).size;

const docRunelle = await benchStartup('runelle doctor', RUNELLE_BIN, ['doctor']);
const docDotnet = await benchStartup('dotnet doctor', 'dotnet', [DOTNET_DLL, 'doctor']);
const apiRunelle = await benchApi('runelle api', RUNELLE_BIN, ['api', '--backend=folio', `--folio-broker=${MOCK_BROKER}`, '--port=0']);
const apiDotnet = await benchApi('dotnet api', 'dotnet', [DOTNET_DLL, 'api', '--backend=folio', `--folio-broker=${MOCK_BROKER}`, '--port=0']);

console.log(JSON.stringify({
  trials: TRIALS,
  sizes: { runelleBinaryBytes: runelleSize, dotnetAppDllsBytes: dotnetDllSize },
  doctorStartupMs: { runelle: docRunelle.medianMs.toFixed(2), dotnet: docDotnet.medianMs.toFixed(2) },
  api: { runelle: apiRunelle, dotnet: apiDotnet },
}, null, 2));
