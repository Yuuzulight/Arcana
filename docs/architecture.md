# Arcana architecture

Folio supplies the renderer, JavaScript engine, and sandboxed content worker. Its standalone broker owns network access under the destination policy. Arcana owns sessions, references, API authentication, profiles, and process lifetime. Mana consumes the Page API for tools, approval activity, annotation, and manual control.

## Page API and events

The loopback server requires a bearer token and checks request origins. Page operations and WebSocket events are scoped to a page identity. Document references are validated before input.

The broker connection reader distinguishes replies from unsolicited events. Arcana forwards events to bounded subscriptions and releases subscriptions on disconnect. Folio encodes rendered frames as PNG for its native event stream. Hosted qualification verifies autonomous timer-driven PNG events, client disconnect, and tab deletion. Verify remaining panel, reconnect, overload, and broker-failure behavior under [#38](https://github.com/Yuuzulight/Arcana/issues/38).

## Storage and lifetime

Local storage belongs to an origin and persistent profile. Session storage belongs to a tab and origin. Restore validates the current origin. Exported state can contain authentication data. Windows job objects and parent monitoring bind broker and worker lifetime to their owner.

## Handoff

An explicit user action opens a validated HTTP or HTTPS URL in the OS default browser. Mana handles approvals and sensitive-page checks.
