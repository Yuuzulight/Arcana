import test from 'node:test'
import assert from 'node:assert/strict'
import { spawn } from 'node:child_process'
import { once } from 'node:events'
import { createHash } from 'node:crypto'
import { mkdtempSync, readFileSync, rmSync } from 'node:fs'
import { createServer } from 'node:http'
import { createRequire } from 'node:module'
import { tmpdir } from 'node:os'
import { dirname, join, resolve } from 'node:path'
import { createInterface } from 'node:readline'
import { setTimeout as delay } from 'node:timers/promises'
import { perform } from '../panel/common.mjs'

test('Mana gates Arcana panel navigation before the packaged broker fetches', async t => {
  const root = resolve(process.env.ARCANA_TEST_MANA)
  const require = createRequire(join(root, 'package.json'))
  const { createApprovalGate } = require('./node-bot/approval-gate')
  const { executePanel, approvalType } = require('./plugins/browser-automation/panel')
  const { ArcanaPageApiClient } = require('./plugins/browser-automation/arcana-page-api-client')
  const dataDir = mkdtempSync(join(tmpdir(), 'arcana-gate-'))
  t.after(() => rmSync(dataDir, { recursive: true, force: true }))
  const gate = createApprovalGate({ dataDir })
  gate.registerExecutor(approvalType, () => true)
  const signal = AbortSignal.timeout(30000)
  let visits = 0
  const site = createServer((req, res) => {
    if (req.url === '/approved') visits++
    res.setHeader('Content-Type', 'text/html')
    res.end('<title>Approved destination</title>')
  })
  site.listen(0, '127.0.0.1')
  await once(site, 'listening', { signal })
  t.after(() => site.close())
  const url = 'http://127.0.0.1:' + site.address().port + '/approved'
  const broker = resolve(process.env.ARCANA_TEST_PACKAGE, 'engines/folio/current/Folio.ContentHost.exe')
  const manifest = JSON.parse(readFileSync(resolve(process.env.ARCANA_TEST_PACKAGE, 'arcana-build.json')))
  const native = JSON.parse(readFileSync(join(dirname(broker), 'native-build.json')))
  assert.equal(native.sourceDirty, false)
  assert.equal(native.sourceCommit, manifest.folioCommit)
  assert.equal(native.executableSha256, manifest.folioBrokerSha256)
  assert.equal(createHash('sha256').update(readFileSync(broker)).digest('hex'), native.executableSha256)
  t.diagnostic('Folio ' + native.sourceCommit)
  const cli = spawn('dotnet', ['src/Arcana.Cli/bin/Release/net10.0/Arcana.Cli.dll', 'api',
    '--backend=folio', '--folio-broker=' + broker, '--allow-private-network',
    '--arcana-parent-pid=' + process.pid], {
    windowsHide: true, stdio: ['ignore', 'pipe', 'inherit'],
    env: { ...process.env, FOLIO_GPU_WORKER: '0', DOTNET_PROCESSOR_COUNT: '1' }
  })
  t.after(async () => {
    if (cli.exitCode === null && cli.signalCode === null) {
      const exited = once(cli, 'exit', { signal: AbortSignal.timeout(5000) })
      cli.kill()
      await exited
    }
  })
  const output = createInterface({ input: cli.stdout })
  const [line] = await once(output, 'line', { signal })
  const ready = JSON.parse(line)
  assert.equal(ready.backend, 'folio')
  const client = new ArcanaPageApiClient(ready)
  const { pageId } = await client.createPage('about:blank', { signal })
  try {
    const host = {
      dispatch: (action, signal) => executePanel({
        action, signal, client, gate, active: pageId, sessionId: 'fixture',
        tabs: [{ pageId }], guard: () => signal.throwIfAborted()
      })
    }
    for (const decision of ['deny', 'allow-once']) {
      const result = perform(host, { op: 'navigate', pageId, url }, signal)
      const settled = decision === 'deny' ? assert.rejects(result, { code: 'approval_required' }) : result
      const premature = settled.then(() => true, error => error)
      while (!gate.listPending().length) {
        const early = await Promise.race([premature, delay(10, false, { signal })])
        if (early instanceof Error) throw early
        assert.equal(early, false, 'Action settled before approval')
      }
      const pending = gate.listPending()
      assert.equal(pending.length, 1)
      assert.equal(pending[0].forceReview, true)
      assert.equal(visits, 0)
      await gate.decide(pending[0].id, decision)
      await settled
      assert.equal(gate.listPending().length, 0)
      const snapshot = await client.snapshot(pageId, { signal })
      assert.equal(snapshot.url, decision === 'deny' ? 'about:blank' : url)
      assert.equal(visits, decision === 'deny' ? 0 : 1)
    }
  } finally {
    await client.closePage(pageId, { signal: AbortSignal.timeout(5000) })
  }
})
