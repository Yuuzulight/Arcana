# Arcana panel modules

The Windows package includes panel/index.mjs. Mana integration remains pending.
Import the module in trusted desktop UI code. Never load it in a browsed origin.
Create one inspector per browser session and call mount(container, host, session).
Call the returned disposer on unmount. Keep the same inspector on reconnect,
record the reconnect with session.observe({ op: 'reconnect' }, reconnect),
and remount with the replacement client. Dispose before switching profiles and
discard the old session. Wrap ordinary Mana Page API calls with session.wrap(client)
to include activity outside the panel. Avoid double wrapping the panel client.

## Host contract

- Provide a stable opaque profile string (whitespace is significant) and private persistent Web Storage-compatible
  storage. Use a separate profile store per user. The panel never exports cookies
  or origin storage. Workspaces accept 1 to 50 tabs. Saving rejects the whole set for unsupported URLs.
- activePage() returns the selected page ID. orderedTabs({ signal }) returns the authenticated
  tabs in UI order with targetId, title and url. Supply inspector(pageId => tabId)
  if tab IDs differ from page IDs.
- client.snapshot(pageId, { signal }) uses Mana's authenticated Page API client.
  Expose only the approved bridge to the UI. Keep bearer tokens in the backend.
- dispatch(action, signal) must enforce existing Mana policy and approvals,
  verify page ownership and expected URL before acting, respect aborts and
  return { ok: true } only after success. A refusal returns { ok: false, code }
  with policy_refused, approval_required, stale_reference or handoff_required.
  No auto-approval or automatic OS launch. For a routine handoff use Mana's
  existing explicit browser control. Retry is manual and can repeat an action
  if the connection failed after the action took effect.
- Route navigate, click, fill and select through the normal Page API with
  pageId, url, ref and value as applicable. For open use the same Folio profile
  and normal createPage path, insert before the optional page ID in before,
  and return { ok: true, pageId }. activate selects pageId. handoff goes through
  the existing explicit OS browser flow after URL validation.

## Verification

Run node --test --test-concurrency=1 tests/panel/*.test.mjs with Node 22.
Tests use simulated clients, storage and DOM. Before release verify the mounted
Mana panel against the pinned packaged Folio build, including persistent replay
after restart, changed targets, actual approval stops, profile separation,
partial restore, explicit handoff and reconnect. The inspector retains only the
latest 100 operations in memory and shows reduced control snapshots.
