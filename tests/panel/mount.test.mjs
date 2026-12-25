import test from 'node:test'
import assert from 'node:assert/strict'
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
