import test from 'node:test'
import assert from 'node:assert/strict'
import { capture, workspaces, restore } from '../../panel/workspaces.mjs'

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
