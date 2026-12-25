import test from 'node:test'
import assert from 'node:assert/strict'
import { MAX_TABS, capture, workspaces, restore } from '../../panel/workspaces.mjs'

const tabs = ['a','b','c'].map(title => ({ title, targetId: title, url: 'https://example.org/' + title, cookie: 'secret' }))
const item = capture(tabs, 'b')

test('profile-scoped metadata and CRUD survive reopen', () => {
  const data = new Map()
  const host = { profile: 'a', storage: { getItem: k => data.get(k), setItem: (k,v) => data.set(k,v) } }
  workspaces(host).save('draft', item)
  assert.deepEqual(workspaces({ ...host, profile: 'b' }).list(), [])
  workspaces(host).rename('draft', 'saved')
  assert.deepEqual(workspaces(host).get('saved'), item)
  assert.doesNotMatch(JSON.stringify([...data]), /secret|targetId/)
  workspaces(host).remove('saved')
  assert.deepEqual(workspaces(host).list(), [])
})

test('reject unsupported and sensitive destinations before saving or opening', () => {
  for (const url of ['file:///x','javascript:alert(1)','https://user:pass@host','https://host/?token=x','https://host/#token']) {
    assert.throws(() => capture([{ url, targetId: 'a' }], 'a'))
    assert.throws(() => restore({}, { tabs: [{ url }], active: 0 }))
  }
  assert.throws(() => capture(tabs, 'unknown'))
})

test('partial restore, explicit retry inserts before next success and selects original', async () => {
  const calls = []
  let rows
  const retry = restore({ dispatch: async action => {
    calls.push(action)
    if (calls.length === 2) throw { code: 'handoff_required' }
    return { ok: true, pageId: action.url?.slice(-1) }
  } }, item, value => { rows = value })
  await retry()
  assert.deepEqual(calls.map(a => a.url), tabs.map(t => t.url))
  assert.match(rows[1].state, /default browser/)
  await retry(1)
  assert.deepEqual(calls.slice(3), [{ op: 'open', url: tabs[1].url, before: 'c' }, { op: 'activate', pageId: 'b' }])
  assert.equal(rows[1].state, 'Selected')
})

test('opaque profile IDs preserve whitespace while display names are trimmed', () => {
  const data = new Map()
  const storage = { getItem: k => data.get(k), setItem: (k,v) => data.set(k,v) }
  for (const profile of ['A', 'A ', ' A']) {
    const store = workspaces({ storage, profile })
    assert.deepEqual(store.list(), [])
    store.save(' draft ', item)
    assert.deepEqual(store.list(), ['draft'])
  }
  assert.equal(data.size, 3)
})

test('reject oversized workspaces before dispatch and publish only changed rows at the limit', async () => {
  const calls = []
  const host = { dispatch: async action => {
    calls.push(action)
    return { ok: true, pageId: String(calls.length) }
  } }
  const large = Array(MAX_TABS + 1).fill(tabs[0])
  assert.throws(() => capture(large, 'a'))
  assert.throws(() => restore(host, { tabs: large, active: 0 }, () => {}))
  assert.equal(calls.length, 0)
  const views = new Set(), updates = []
  const retry = restore(host, capture(large.slice(1), 'a'), (rows, index) => {
    views.add(rows)
    updates.push(index)
  })
  await retry()
  assert.equal(calls.length, MAX_TABS + 1)
  assert.equal(views.size, 1)
  assert.deepEqual(updates, [...Array.from({ length: MAX_TABS }, (_, i) => [i, i]).flat(), 0])
})

test('a profile switch alone stops a pending open and blocks retry', async () => {
  const gate = Promise.withResolvers()
  const calls = [], updates = []
  const host = { profile: 'A', dispatch: action => { calls.push(action); return gate.promise } }
  const retry = restore(host, item, (rows, i) => updates.push(rows[i].state))
  const pending = retry()
  host.profile = 'B'
  gate.resolve({ ok: true, pageId: 'wrong-profile' })
  await pending
  await retry()
  assert.equal(calls.length, 1)
  assert.deepEqual(updates, ['Opening'])
})

test('abort while activation is pending suppresses late outcomes and further retries', async () => {
  const controller = new AbortController()
  const activating = Promise.withResolvers(), gate = Promise.withResolvers()
  const updates = [], calls = []
  const host = { dispatch: async (action, signal) => {
    calls.push(action.op)
    if (action.op === 'open') return { ok: true, pageId: 'p' }
    activating.resolve(signal)
    return gate.promise
  } }
  const retry = restore(host, { tabs: [tabs[0]], active: 0 },
    (rows, i) => updates.push(rows[i].state), controller.signal)
  const pending = retry()
  const signal = await activating.promise
  controller.abort()
  assert.ok(signal.aborted)
  gate.reject(new Error('late failure'))
  await pending
  await retry()
  assert.deepEqual(calls, ['open', 'activate'])
  assert.deepEqual(updates, ['Opening', 'Opened'])
})
