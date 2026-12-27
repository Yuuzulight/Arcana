# Arcana page API v1

Mana uses this loopback contract to control Arcana pages. This document follows the current source tree.

## Version and transport

- The current contract version is `v1`.
- HTTP binds to `127.0.0.1` only. A server may choose an ephemeral port and must report the selected port to its host.
- Every request carries `Authorization: Bearer <token>`.
- After bearer authentication, the server accepts a missing or blank `Origin` header or an absolute URI whose host is `127.0.0.1`, `localhost` or `[::1]`, regardless of scheme or port. Other origins receive `403 origin_forbidden`. This check is independent of the Folio navigation allowlist and private-network settings.
- JSON uses UTF-8. Unknown request fields are ignored; unknown operation names and malformed required fields return `400`.
- `GET /v1/health` returns `{ "apiVersion": "v1", "engine": { ... } }` and does not create a browser page.
- WebSocket events use `GET /v1/events?pageId={pageId}`; each message is `{ "type": "event", "pageId": "...", "name": "...", "data": { ... } }`.
- Pass `event=Page.screencastFrame` to receive only rendered frames. Folio retains at most two queued frames per filtered subscription and replaces the oldest queued frame when the client falls behind.

## Page lifecycle

- `GET /v1/tabs` lists live page targets with stable `targetId`, URL, and title fields.
- `POST /v1/pages` with `{ "url": "https://..." }` creates a page and returns `{ "pageId": "...", "url": "..." }`. For self-contained fixtures, `{ "html": "..." }` creates an `about:blank` page with the supplied inline document; HTML is limited to 1 MiB and cannot be combined with a non-blank URL. The inline document has no network resource broker or cookie origin.
- `DELETE /v1/pages/{pageId}` closes the page.
- `POST /v1/pages/{pageId}/navigate` with `{ "url": "https://..." }` navigates and waits for `readyState=complete`.
- `POST /v1/pages/{pageId}/back`, `/forward`, and `/reload` perform history or reload operations.

## Snapshot and actions

- `GET /v1/pages/{pageId}/snapshot` returns the stable-ref snapshot, readable text, and truncation flags.
- `POST /v1/pages/{pageId}/click` with `{ "ref": "e1" }` clicks a live reference.
- `POST /v1/pages/{pageId}/fill` with `{ "ref": "e1", "value": "..." }` fills a live text control.
- `POST /v1/pages/{pageId}/select` with `{ "ref": "e1", "value": "..." }` selects an option.
- `POST /v1/pages/{pageId}/press` with `{ "key": "Enter" }` sends a key.
- `POST /v1/pages/{pageId}/scroll` with `{ "deltaX": 0, "deltaY": 600 }` scrolls the page.
- `POST /v1/pages/{pageId}/upload` with `{ "ref": "e1", "path": "C:\\..." }` sets a file input selected by a live ref.
- `GET /v1/pages/{pageId}/screenshot` returns PNG bytes.
- `POST /v1/pages/{pageId}/evaluate` with `{ "expression": "..." }` evaluates a page expression and returns its JSON value.
- `POST /v1/pages/{pageId}/wait` accepts `selector`, `text`, `expression` or `networkidle` as the condition. For example, `{ "condition": "networkidle", "value": "", "timeoutMs": 10000 }` waits for 300 ms of network inactivity by default on the [pinned Folio broker](https://github.com/Yuuzulight/Folio/blob/8568f7665ae7f15efac2321fbf5e5957ef39c2d1/tools/Folio.ContentHost/HeadlessContentBroker.cs#L685-L689). The API requires `value` even though `networkidle` ignores it.

Stable refs are scoped to a page and document. A navigation, document replacement, or detached element invalidates old refs and returns `409` with code `stale_reference`; callers must request a new snapshot. Input values and password contents never appear in snapshots or event payloads.

## State and diagnostics

- `GET /v1/pages/{pageId}/cookies` returns an object with a `cookies` array. Send the array itself to `PUT /v1/pages/{pageId}/cookies` to set cookies.
- `GET /v1/pages/{pageId}/storage` exports origin-scoped storage. Folio returns an empty `cookies` array. Keep it empty when restoring with `PUT` or `POST` to the same path. A nonempty array returns HTTP `501` with code `unsupported_operation`.
- `POST /v1/pages/{pageId}/cdp` with `{ "method": "...", "parameters": { ... } }` is backend-specific. Folio rejects raw CDP calls with HTTP `501` and code `unsupported_operation`. Use the Page API and its event stream instead.
- `GET /v1/pages/{pageId}/logs` returns bounded console and network diagnostics; live diagnostics are delivered on `/v1/events?pageId={pageId}`.
- Upload, download, request interception, screencast, and manual input are event/API extensions. They must preserve the same token, origin, page identity, and redaction rules.

## Errors

Errors are JSON objects with a stable code and human-readable message: `{ "error": { "code": "...", "message": "..." } }`. The first version uses `400` for malformed input, `401` for a missing or invalid bearer token, `403` for origin/policy rejection, `404` for unknown pages, `409` for stale refs or conflicting state, `408` for condition timeouts, `500` for unexpected engine failures, and `501` (`unsupported_operation`) for operations the backend does not support.
