import test from 'node:test'
import assert from 'node:assert/strict'
import { inspector } from '../../panel/index.mjs'

test('per-page snapshots, stale errors and reconnect do not retain credentials or values', async () => {
  const session = inspector(id => 'tab-' + id)
  const client = session.wrap({
    snapshot: async id => ({ url: 'https://example.org/?secret', text: 'secret',
      elements: [{ reference: 'e1', name: id, value: 'secret' }, { sensitive: true, name: 'secret' }] }),
    click: async () => { throw { code: 'stale_reference', message: 'secret' } },
    fill: async () => true
  })
  await client.snapshot('a')
  await client.snapshot('b')
  await client.fill('a', 'e1', 'secret')
  await assert.rejects(client.click('b', 'e1'))
  await session.observe({ op: 'reconnect' }, async () => true)
  await client.fill('a', 'e1', 'secret')
  const rows = session.read()
  assert.equal(rows[2].snapshot.elements[0], 'e1 a')
  assert.equal(rows[3].tab, 'tab-b')
  assert.match(rows[3].state, /Page changed/)
  assert.equal(rows[5].snapshot, undefined)
  assert.doesNotMatch(JSON.stringify(rows), /secret/)
})

test('policy failure and explicit handoff, bounded and clearable', async () => {
  const session = inspector()
  for (let i = 0; i < 100; i++) await session.observe({ op: 'reload', pageId: 'p' }, async () => {})
  await session.observe({ op: 'click', pageId: 'p' }, async () => ({ status: 403 }), true)
  await session.observe({ op: 'handoff', url: 'https://example.org/private' }, async () => ({ ok: true }), true)
  const rows = session.read()
  assert.equal(rows.length, 100)
  assert.equal(rows[0].id, 3)
  assert.match(rows.at(-2).state, /policy/)
  assert.match(rows.at(-1).state, /OS default browser/)
  assert.doesNotMatch(JSON.stringify(rows), /private/)
  const pending = session.wrap({ snapshot: async () => ({ elements: [] }) }).snapshot('p')
  session.clear()
  await pending
  assert.deepEqual(session.read(), [])
})
