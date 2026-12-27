# Arcana

Arcana lets a desktop application control browser pages through a local, authenticated API. [Mana](https://github.com/Yuuzulight/Mana) uses it to inspect pages, act on elements and show browser activity. You can also run the CLI directly or connect your own HTTP client.

[**Folio**](https://github.com/Yuuzulight/Folio) renders documents, runs JavaScript in a sandboxed worker and brokers network requests. **Arcana** starts and stops the broker, manages pages and profiles, and exposes the [Page API v1](docs/page-api.md) over loopback HTTP and WebSocket. Mana handles approvals and decides when to offer manual control.

## Try the Windows x64 release

Download the ZIP and checksum from [v1.0.0](https://github.com/Yuuzulight/Arcana/releases/tag/v1.0.0). Compare the SHA-256 from `Get-FileHash .\arcana-v1.0.0-win-x64.zip` with the published checksum. Extract the entire self-contained package, keeping `engines/folio/current` and its fonts in place. In PowerShell, change to the directory containing the CLI.

```powershell
.\Arcana.Cli.exe doctor
.\Arcana.Cli.exe snapshot https://example.com/ --folio-allow-origin=https://example.com
```

Check that `doctor` resolves Folio. The second command visits the allowed site, prints a JSON snapshot and exits. For a session that stays open, run

```powershell
.\Arcana.Cli.exe api --folio-allow-origin=https://example.com
```

The startup JSON includes an `endpoint` ending in `/` and a generated `token`. Keep the token private. In a second PowerShell window, paste those two values at the prompts.

```powershell
$endpoint = Read-Host 'Endpoint'
$token = Read-Host 'Token'
$headers = @{ Authorization = "Bearer $token" }
Invoke-RestMethod "${endpoint}v1/health" -Headers $headers
$page = Invoke-RestMethod "${endpoint}v1/pages" -Method Post -Headers $headers `
    -ContentType 'application/json' -Body '{"url":"https://example.com/"}'
$url = "${endpoint}v1/pages/$($page.pageId)"
try {
    Invoke-RestMethod "$url/snapshot" -Headers $headers
} finally {
    Invoke-RestMethod $url -Method Delete -Headers $headers
}
```

Stop the server with Ctrl+C. The default address is `127.0.0.1` with an automatically selected port. Authenticate WebSocket connections to `/v1/events?pageId={pageId}` with the same bearer header.

## Develop against main

- Open and close tabs, navigate history, inspect text and element references, click, fill forms, select options and send keys. Refresh the snapshot after navigation or a stale reference.
- Capture PNG screenshots, inspect console activity and subscribe to page events. For rendered frames, use `/v1/events?pageId={pageId}&event=Page.screencastFrame`. Slow subscribers can miss frames.
- For an offline fixture, send `{"html":"<h1>Hello</h1>"}` to `POST /v1/pages`. Inline documents are limited to 1 MiB and have no network broker or cookie origin.
- Embed the [panel modules](docs/panel.md) in a trusted desktop UI. Keep them out of browsed pages.

### Defaults and limits

Folio starts with no allowed destinations. Repeat `--folio-allow-origin=` for each required HTTPS origin or path prefix. Private networking is off by default. HTTP loopback fixtures require both `--allow-private-network` and an explicit loopback entry.

Pass `--profile=DIR` to `api` to persist origin-local storage. Session storage stays scoped to a tab and origin. Protect saved state like credentials. Folio storage restore does not accept cookies.

Folio does not expose raw CDP. Some sites still fail the [compatibility gate](docs/m2-parity.md). For an explicit user handoff, `Arcana.Cli.exe fallback https://example.com/` opens a validated HTTP(S) URL in the OS default browser, outside the managed session.

### Which revisions work together?

| Consumer | Arcana | Folio |
| --- | --- | --- |
| [Windows v1.0.0](https://github.com/Yuuzulight/Arcana/releases/tag/v1.0.0) | `8883ac59` | `8369feed` |
| This source tree | main | [`8568f766`](folio.lock.json) |
| [Mana source lock](https://github.com/Yuuzulight/Mana/blob/1073c9f455085d68dda9c6ab02a371c5208cfbaa/tools/arcana.lock.json) | `3b68bada` | `1ab2757c` |

Keep the CLI and broker together. Older brokers can reject newer startup flags. The [architecture notes](docs/architecture.md) distinguish packaged tests from pending native verification of the current pin. The [Mana launcher](https://github.com/Yuuzulight/Mana/blob/1073c9f455085d68dda9c6ab02a371c5208cfbaa/plugins/browser-automation/arcana-engine.js#L122-L155) shows how a host starts the API and connects its client.

## Build and qualify

Use Windows x64, PowerShell 7, the [.NET 10 SDK](global.json) and Windows C++ build tools for Native AOT. From the Arcana root, use a clean sibling Folio checkout at the exact commit in [folio.lock.json](folio.lock.json).

```powershell
$pin = (Get-Content .\folio.lock.json -Raw | ConvertFrom-Json).sourceCommit
$publish = Join-Path $PWD '..\Folio\artifacts\arcana-qualification'
pwsh -NoProfile -File ..\Folio\tools\publish-content-host.ps1 -Destination $publish -Runtime win-x64
dotnet build .\Arcana.slnx -c Release
.\tools\test-folio-qualification.ps1 -Broker (Join-Path $publish 'Folio.ContentHost.exe')
```

After qualification, follow the [Windows workflow](.github/workflows/folio-qualification.yml) to package with `tools/package-win-x64.ps1 -FolioPublish $publish -FolioCommit $pin -OutputZip .\arcana-win-x64.zip`. Packaging records both revisions and the broker hash and writes a ZIP checksum. Code signing is postponed.

The Windows package supports only Folio. Source builds retain the experimental Obscura parity path with its own [engine pin](engine.lock.json). See the [roadmap](docs/roadmap.md) for remaining work.

## Earlier qualification

On 2026-11-30, CI at Arcana `a24262e7aeae85470de10aa937e08a4a55c997c2` passed all 16 required native Folio tests with zero skips, 34 runtime tests, and two shutdown tests. It built and smoke-tested the Windows package with Folio `19dd4a139d66a704d4afc5f4bb259166ab04a496`. [Qualification run](https://github.com/Yuuzulight/Arcana/actions/runs/46367750064)

The native frame test observes changing PNG images from page timers without screenshot polling. Mana package verification is tracked in [#38](https://github.com/Yuuzulight/Arcana/issues/38). See [compatibility](docs/m2-parity.md) for the website gate.

## License

Arcana is available under the [Mashiron License, Version 1.0 (Mashiron-1.0)](LICENSE). You may use Arcana in commercial projects subject to the license terms, including attribution and restrictions on third-party AI training. See [NOTICE](NOTICE) for attribution and third-party component licenses.
