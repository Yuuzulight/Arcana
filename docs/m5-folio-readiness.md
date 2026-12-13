# Folio backend readiness

## Published release

[Arcana 1.0.0](https://github.com/Yuuzulight/Arcana/releases/tag/v1.0.0) identifies Arcana `8883ac59505a1dc59fd1c8b9f950d36bd066a973` and Folio `8369feed0bd96f94bd693b806584a5a63c9ec0a8`. Its release notes record 14 required broker tests passing.

## Follow-up candidate

On 2026-11-30, [the branch CI run](https://github.com/Yuuzulight/Arcana/actions/runs/46367750064) passed all 16 required Folio tests with zero failures and zero skips at Arcana `a24262e7aeae85470de10aa937e08a4a55c997c2`. It also passed 34 runtime tests and two shutdown tests.

- Folio source revision `19dd4a139d66a704d4afc5f4bb259166ab04a496`.
- Native broker SHA-256 `7d1da356fedbd28408bad77088acd31a2b7a5d4b1ae7be7289f807f04e3849ab`.
- Test report `folio-0487769dd4914b34af9cf51cf44edad2.trx` in the qualification artifact.
- The workflow builds the broker from clean pinned source, packages the matching Arcana build, verifies package provenance, and smoke-tests the extracted Windows executable on HTTPS.

The suite covers sandbox startup, process lifetime, request cancellation, navigation policy, external scripts, storage persistence and isolation, input, diagnostics, interception, and native frame delivery. The frame test receives three PNG events while a page timer changes rendering, verifies different image data, then disconnects the client and deletes its tab.

## Remaining acceptance

Mana package verification is tracked in [#38](https://github.com/Yuuzulight/Arcana/issues/38). Broader website qualification remains open in [M2](m2-parity.md).

## Windows CI gate

The `combined-folio` job in [parity.yml](../.github/workflows/parity.yml) reads the revision from `folio.lock.json`. Its [qualification workflow](../.github/workflows/folio-qualification.yml) builds the Windows x64 broker from clean source and requires all 16 checks to pass. It packages the matching Arcana revision, checks the package provenance, and smoke-tests HTTPS navigation.

## Reproduce

Build the pinned Folio native host and run `tools/test-folio-qualification.ps1 -Broker PATH_TO_FOLIO_CONTENT_HOST`. Archive the emitted JSON metadata and TRX report together with the native build manifest. Use `tools/package-win-x64.ps1` from clean source to create the Windows candidate and checksum.
