# Arcana

Arcana is Mana's browser runtime, powered by the sandboxed [Folio content host](https://github.com/Yuuzulight/Folio). It serves the [Page API](docs/page-api.md) over authenticated loopback HTTP and WebSocket connections. Explicit handoff opens a validated web URL in the OS default browser.

## Install and run

Download the Windows x64 ZIP and checksum from the [release page](https://github.com/Yuuzulight/Arcana/releases). Verify the checksum and extract the complete archive, including engines/folio/current and its fonts. Run Arcana.Cli.exe doctor.

Start the API with Arcana.Cli.exe api --folio-allow-origin=https://example.com. Use the endpoint and bearer token printed at startup. Configure allowed destinations explicitly and use --profile=DIR for a persistent profile.

CI qualifies the Folio revision in `folio.lock.json`. The Obscura parity job uses the separate pin in `engine.lock.json`.

## Build and qualify

Use Windows x64, the .NET 10 SDK, and Windows C++ build tools. Build the full Folio native content-host publish from a pinned clean revision. Build Arcana.slnx in Release, then run tools/test-folio-qualification.ps1 with -Broker pointing at that host.

Run tools/package-win-x64.ps1 with -FolioPublish, -FolioCommit, and -OutputZip. Packaging records both source revisions and the broker hash and writes a ZIP checksum.

See [architecture](docs/architecture.md), [roadmap](docs/roadmap.md), and [compatibility](docs/m2-parity.md) for verification boundaries. Code signing is postponed.

## Current follow-up status

The [Arcana 1.0.0 release](https://github.com/Yuuzulight/Arcana/releases/tag/v1.0.0) records the source revisions used for that Windows package.

On 2026-11-30, CI at Arcana `a24262e7aeae85470de10aa937e08a4a55c997c2` passed all 16 required native Folio tests with zero skips, 34 runtime tests, and two shutdown tests. It built and smoke-tested the Windows package with Folio `19dd4a139d66a704d4afc5f4bb259166ab04a496`. [Qualification run](https://github.com/Yuuzulight/Arcana/actions/runs/46367750064)

The native frame test observes changing PNG images from page timers without screenshot polling. Mana package verification is tracked in [#38](https://github.com/Yuuzulight/Arcana/issues/38). See [compatibility](docs/m2-parity.md) for the website gate.

## License

Arcana is available under the [Mashiron License, Version 1.0 (Mashiron-1.0)](LICENSE). You may use Arcana in commercial projects subject to the license terms, including attribution and restrictions on third-party AI training. See [NOTICE](NOTICE) for attribution and third-party component licenses.
