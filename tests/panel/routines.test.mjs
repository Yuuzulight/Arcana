import test from 'node:test'
import assert from 'node:assert/strict'
import { routines, preview } from '../../panel/routines.mjs'

const url = 'https://example.org/'
const target = { role: 'textbox', name: 'Search', reference: 'fresh' }
const steps = [{ op: 'navigate', url }, { op: 'fill', url, ...target, input: 'term' }]
function fixture() {
  const calls = [], states = [], data = new Map()
  const host = {
    profile: 'one', storage: { getItem: k => data.get(k), setItem: (k,v) => data.set(k,v) },
    client: { snapshot: async () => ({ url, elements: [target] }) },
    dispatch: async a => { calls.push(a); return { ok: true } }
  }
  const start = () => preview(host, 'p', routines(host).get('demo'),
    new Map([['term', 'secret']]), s => states.push(s))
  routines(host).save('demo', steps)
  return { host, start, calls, states, data }
}

test('reloaded definition drops references and never saves input values', async () => {
  const { start, calls, states, data } = fixture()
  const run = start()
  assert.equal(calls.length, 0)
  await run.run()
  assert.deepEqual(calls, [{ op: 'navigate', url, pageId: 'p' },
    { op: 'fill', url, pageId: 'p', value: 'secret', ref: 'fresh' }])
  assert.equal(states.at(-1).completed, 2)
  assert.doesNotMatch(JSON.stringify([...data]), /secret|fresh/)
})

for (const elements of [[], [target, target], [{ ...target, sensitive: true }]]) {
  test('pause and retry with ' + JSON.stringify(elements), async () => {
    const { host, start, calls, states } = fixture()
    const run = start()
    const snapshot = host.client.snapshot
    host.client.snapshot = async () => ({ url, elements })
    await run.run()
    assert.equal(calls.length, 1)
    assert.equal(states.at(-1).completed, 1)
    host.client.snapshot = snapshot
    await run.run()
    assert.equal(calls.length, 2)
  })
}

for (const code of ['approval_required','policy_refused','handoff_required']) {
  test(code, async () => {
    const { host, start, states } = fixture()
    host.dispatch = async () => ({ code })
    const run = start()
    await run.run()
    assert.equal(states.at(-1).completed, 0)
    run.cancel()
    await run.run()
    assert.equal(states.at(-1).state, 'Cancelled')
  })
}

test('cancel during snapshot prevents dispatch', async () => {
  const { host, start, calls } = fixture()
  const run = start()
  host.client.snapshot = async () => { run.cancel(); return { url, elements: [target] } }
  await run.run()
  assert.equal(calls.length, 1)
})
