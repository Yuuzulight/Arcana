# Folio real-flow compatibility

The follow-up gate exercises Mana against websites and local fixtures. The last inspected complete log, C:/ManaAI/gate-run9.log, recorded 54/57 counted jobs passing. A later focused Wikipedia long-page pass does not replace a full gate run.

## Open website failures

- Practice Software Testing rendered zero controls in the last probe. Local fixes for string comparisons and inherited super calls progressed initialization. The next observed errors involve an unresolved o.get() call and repeated runningTick failures. Verify the shop and add-to-cart flow after fixing them.
- Project Gutenberg returned HTTP 503 during the last external check. Recheck availability and rerun its search flow.

Keep tracked-site outcomes visible and record any exclusion explicitly. The compatibility handoff requests five consecutive complete passing runs.

## Measurements

On 2026-11-16, Arcana 9dc8dcb with Folio a0b3d03a measured 689 ms startup and 41.7 MB API working set with one tab, and 702 ms and 45 MB with three tabs. These exclude Folio broker and worker memory. Remeasure the final candidate with total process memory.

The 72-hour unattended soak is outside the release criteria.
