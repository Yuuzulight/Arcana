# Arcana roadmap

Arcana runs on Folio and exposes the Page API to Mana. Explicit handoff opens the OS default browser.

## M0 — Process lifetime

Ownership and cleanup are implemented. Reverify host crash, broker exit, cancellation, and request draining after protocol changes.

## M1 — Page API and Mana

The authenticated API and Mana migration shipped through Mana #1540. Preserve the contract and run the real-engine consumer tests for updates.

## M2 — Website compatibility

Active follow-up. Resolve Practice Software Testing initialization errors, recheck Gutenberg, complete the maintained gate, and measure the final candidate. See [compatibility](m2-parity.md). The 72-hour soak is outside release criteria.

## M3 — Live view, approvals, annotation

Mana has panel and annotation integration. The native frame regression passed in hosted Windows qualification on 2026-11-30 with changing PNG events from page timers, followed by client disconnect and page deletion. Verify reconnect, queue bounds, and the actual panel under [#38](https://github.com/Yuuzulight/Arcana/issues/38).

## M4 — Manual control and handoff

Verify pointer, keyboard, scroll, annotation redaction, and same-tab hand-back on the final package. Recheck sign-in and CAPTCHA handoff.

## M5 — Folio qualification

The published release records 14 broker tests passing. The follow-up candidate passed all 16 required tests in hosted Windows CI on 2026-11-30. Maintained website coverage remains open. See [readiness](m5-folio-readiness.md).

## M6 — Publication and follow-up

[Arcana 1.0.0](https://github.com/Yuuzulight/Arcana/releases/tag/v1.0.0) is published with a Windows ZIP and checksum. Website fixes and native-frame qualification remain active follow-up work.

## Deferred signing

Code signing remains postponed.
