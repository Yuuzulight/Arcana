import test from 'node:test'
import assert from 'node:assert/strict'
import { MAX_TABS, workspaces } from '../../panel/workspaces.mjs'
import { inspector, mount } from '../../panel/index.mjs'

class Node {
  children = []
  append(...nodes) { this.children.push(...nodes) }
  replaceChildren(...nodes) { this.children = nodes }
  remove() { this.removed = true }
  find(predicate) {
    if (predicate(this)) return this
    for (const child of this.children) {
      const found = child.find(predicate)
      if (found) return found
    }
  }
}

test('panel preview, approved replay, workspace and clear share a session', async t => {
  globalThis.document = { createElement: tag => Object.assign(new Node(), { tag }) }
  t.after(() => { delete globalThis.document })
  const root = new Node(), data = new Map(), session = inspector(), calls = []
  const url = 'https://example.org/'
  const host = {
    storage: { getItem: key => data.get(key), setItem: (key, value) => data.set(key, value) },
    profile: 'profile', activePage: () => 'p',
    orderedTabs: async () => [{ targetId: 'p', url }],
    client: { snapshot: async () => ({ url, elements: [
      { role: 'textbox', name: 'Search', reference: 'e1' },
      { role: 'button', name: 'Search', reference: 'e2' }
    ] }) },
    dispatch: async action => { calls.push(action); return { ok: true, pageId: 'new' } }
  }
  const dispose = mount(root, host, session)
  const click = text => root.find(n => n.tag === 'button' && n.textContent === text).onclick()
  root.find(n => n.placeholder === 'Routine name').value = 'demo'
  await click('Save')
  await click('demo')
  await click('Preview')
  assert.equal(calls.length, 0)
  root.find(n => n.autocomplete === 'off').value = 'private'
  await click('Run / retry stopped step')
  assert.equal(calls[0].value, 'private')
  assert.deepEqual(session.read().map(r => r.op), ['snapshot','fill','snapshot','click'])
  assert.doesNotMatch(JSON.stringify(session.read()), /private/)
  root.find(n => n.placeholder === 'Workspace name').value = 'tabs'
  await click('Save current tabs')
  await click('Restore')
  assert.deepEqual(calls.map(a => a.op), ['fill','click','open','activate'])
  await click('Clear history')
  assert.deepEqual(session.read(), [])
  dispose()
  assert.ok(root.children[0].removed)
})

function workspaceFixture(t, count) {
  let created = 0
  globalThis.document = { createElement: tag => {
    if (tag === 'li') created++
    return Object.assign(new Node(), { tag })
  } }
  t.after(() => { delete globalThis.document })
  const data = new Map(), calls = [], root = new Node()
  const tabs = Array.from({ length: count }, (_, i) => ({ url: 'https://example.org/' + i }))
  const host = {
    storage: { getItem: k => data.get(k), setItem: (k,v) => data.set(k,v) },
    client: {}, profile: 'A', activePage: () => 'p',
    dispatch: async (action, signal) => {
      calls.push({ action, signal })
      return { ok: true, pageId: String(calls.length) }
    }
  }
  workspaces(host).save('saved', { tabs, active: 0 })
  const dispose = mount(root, host, { ...inspector(), subscribe: () => () => {} })
  const click = text => root.find(n => n.tag === 'button' && n.textContent === text).onclick()
  root.find(n => n.placeholder === 'Workspace name').value = 'pending'
  return { host, calls, click, dispose, data, created: () => created }
}

test('dispose aborts pending save and open even if the host ignores cancellation', async t => {
  const { host, calls, click, dispose, data } = workspaceFixture(t, 3)
  const before = [...data]
  const save = Promise.withResolvers(), open = Promise.withResolvers()
  let saveSignal
  host.orderedTabs = ({ signal }) => { saveSignal = signal; return save.promise }
  host.dispatch = (action, signal) => { calls.push({ action, signal }); return open.promise }
  const saving = click('Save current tabs'), restoring = click('Restore')
  assert.equal(calls.length, 1)
  dispose()
  host.profile = 'B'
  assert.ok(saveSignal.aborted)
  assert.ok(calls[0].signal.aborted)
  save.resolve([{ targetId: 'p', url: 'https://example.org/b' }])
  open.resolve({ ok: true, pageId: 'p' })
  await Promise.all([saving, restoring])
  assert.deepEqual([...data], before)
  assert.deepEqual(calls.map(c => c.action.op), ['open'])
})

test('at the limit the workspace creates exactly one list item per tab', async t => {
  const { calls, click, dispose, created } = workspaceFixture(t, MAX_TABS)
  // Count only workspace rows, excluding the independent inspector timeline.
  await click('Restore')
  assert.equal(calls.length, MAX_TABS + 1)
  assert.equal(created(), MAX_TABS)
  dispose()
})
