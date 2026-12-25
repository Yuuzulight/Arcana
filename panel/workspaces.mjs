import { button, check, element, library, perform, reason, web } from './common.mjs'

function validate({ tabs, active }) {
  check(Array.isArray(tabs) && tabs.length && Number.isInteger(active) && active >= 0 && active < tabs.length)
  return { active, tabs: tabs.map(({ url, title }) => {
    const page = web(url)
    check(!page.search && !page.hash)
    return { url: page.href, title: String(title ?? '').slice(0, 200) }
  }) }
}

export const workspaces = host => library(host.storage, host.profile, 'workspaces', validate)

export function capture(tabs, pageId) {
  const active = tabs.findIndex(t => t.targetId === pageId)
  return validate({ tabs, active })
}

export function restore(host, item, update) {
  const { tabs, active } = validate(item)
  const rows = tabs.map(tab => ({ ...tab, state: 'Pending' }))
  const notify = () => update(structuredClone(rows))
  let busy = false
  async function open(index) {
    const row = rows[index]
    row.state = 'Opening'
    notify()
    try {
      const before = rows.slice(index + 1).find(r => r.pageId)?.pageId
      const result = await perform(host, { op: 'open', url: row.url, before })
      check(typeof result.pageId === 'string' && result.pageId)
      row.pageId = result.pageId
      row.state = 'Opened'
    } catch (error) { row.state = reason(error) }
    notify()
  }
  return async function retry(only) {
    if (busy) return
    busy = true
    try {
      for (const [i, row] of rows.entries())
        if (!row.pageId && (only === undefined || i === only)) await open(i)
      const selected = rows[active]
      if (selected.pageId) {
        try {
          await perform(host, { op: 'activate', pageId: selected.pageId })
          selected.state = 'Selected'
        } catch (error) { selected.state = reason(error) }
        notify()
      }
    } finally { busy = false }
  }
}

export function mountWorkspaces(root, host) {
  const store = workspaces(host)
  const name = element('input'), list = element('div'), results = element('ol'), status = element('output')
  name.placeholder = 'Workspace name'
  const control = (text, fn) => button(text, fn, status)
  let restoring = false
  async function attempt(retry, index) {
    if (restoring) return
    restoring = true
    try { await retry(index) }
    finally { restoring = false }
  }
  function refresh() {
    list.replaceChildren()
    for (const key of store.list()) {
      const row = element('div', key)
      row.append(control('Rename to entered name', () => { store.rename(key, name.value); refresh() }),
        control('Delete', () => { store.remove(key); refresh() }),
        control('Restore', () => {
          const retry = restore(host, store.get(key), rows => {
            results.replaceChildren(...rows.map(({ title, url, state }, i) => {
              const li = element('li', (title || url) + ' — ' + state)
              if (!['Opened','Selected','Pending','Opening'].includes(state))
                li.append(control('Retry', () => attempt(retry, i)))
              if (state === reason({ code: 'handoff_required' }))
                li.append(control('Open in default browser', () => perform(host, { op: 'handoff', url })))
              return li
            }))
          })
          return attempt(retry)
        }))
      list.append(row)
    }
  }
  refresh()
  root.append(element('h3', 'Workspaces'), name, control('Save current tabs', async () => {
    const tabs = await host.orderedTabs()
    store.save(name.value, capture(tabs, host.activePage()))
    status.textContent = 'Saved'
    refresh()
  }), element('p', 'Save only HTTP(S) tabs without credentials, queries or fragments.'), list, results, status)
}
