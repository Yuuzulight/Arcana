# Arcana

Arcana is Mana's browser runtime, powered by the sandboxed [Folio content host](https://github.com/Yuuzulight/Folio). It serves the [Page API](docs/page-api.md) over authenticated loopback HTTP and WebSocket connections. Explicit handoff opens a validated web URL in the OS default browser.

## Install and run

Download the Windows x64 ZIP and checksum from the [release page](https://github.com/Yuuzulight/Arcana/releases). Verify the checksum and extract the complete archive, including engines/folio/current and its fonts. Run Arcana.Cli.exe doctor.

Start the API with Arcana.Cli.exe api --folio-allow-origin=https://example.com. Use the endpoint and bearer token printed at startup. Configure allowed destinations explicitly and use --profile=DIR for a persistent profile.

## Build and qualify

Use Windows x64, the .NET 10 SDK, and Windows C++ build tools. Build the full Folio native content-host publish from a pinned clean revision. Build Arcana.slnx in Release, then run tools/test-folio-qualification.ps1 with -Broker pointing at that host.

Run tools/package-win-x64.ps1 with -FolioPublish, -FolioCommit, and -OutputZip. Packaging records both source revisions and the broker hash and writes a ZIP checksum.

See [architecture](docs/architecture.md), [roadmap](docs/roadmap.md), and [compatibility](docs/m2-parity.md) for verification boundaries. Code signing is postponed.
