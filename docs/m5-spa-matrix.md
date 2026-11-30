# Folio capability and website matrix

The published 1.0 release identifies Arcana 8883ac59505a1dc59fd1c8b9f950d36bd066a973 and Folio 8369feed0bd96f94bd693b806584a5a63c9ec0a8. Release notes report 14 required broker tests passing. The follow-up candidate at Arcana a24262e passed 16 required tests in [hosted Windows qualification](https://github.com/Yuuzulight/Arcana/actions/runs/46367750064) on 2026-11-30, using Folio 19dd4a1.

| Area | Evidence and remaining verification |
| --- | --- |
| Sandbox and lifetime | Required suite covers startup, host exit, cancellation, and broker failure. |
| HTTPS | Suite covers allowlisted pages, relative scripts, redirects, and refusal. |
| Snapshot and input | Suite covers mutation, references, keyboard, pointer, selection, and scroll. |
| Storage | Suite covers origin separation and persistence. Rerun final profile configuration. |
| Native live frames | On 2026-11-30, FolioStreamsChangingFramesWithoutPageApiPolling passed against the pinned native broker in hosted Windows CI. Three native PNG events included different image data from timer-driven changes. Client disconnect and tab deletion passed. Actual Mana panel and overload/reconnect coverage remain under #38. |
| Website flows | Last inspected full gate recorded 54/57. See m2-parity.md. |

Record final revisions, broker hash, reports, skips, and site outcomes before closing follow-up qualification.
