# Arcana architecture

Folio supplies the renderer, JavaScript engine, and sandboxed content worker. Its standalone broker owns network access under the destination policy. Arcana owns sessions, references, API authentication, profiles, and process lifetime. Mana consumes the Page API for tools, approval activity, annotation, and manual control.

## Page API and events

The loopback server requires a bearer token and checks request origins. Page operations and WebSocket events are scoped to a page identity. Document references are validated before input.

The broker connection reader distinguishes replies from unsolicited events. Arcana forwards events to bounded subscriptions and releases subscriptions on disconnect. Folio encodes rendered frames as PNG for its native event stream. Hosted qualification verifies autonomous timer-driven PNG events, client disconnect, and tab deletion. Verify remaining panel, reconnect, overload, and broker-failure behavior under [#38](https://github.com/Yuuzulight/Arcana/issues/38).

## Storage and lifetime

Local storage belongs to an origin and persistent profile. Session storage belongs to a tab and origin. Restore validates the current origin. Exported state can contain authentication data. Windows job objects and parent monitoring bind broker and worker lifetime to their owner.

## Handoff

An explicit user action opens a validated HTTP or HTTPS URL in the OS default browser. Mana handles approvals and sensitive-page checks.

## Packaged broker qualification

Arcana base `a331ad7a6bb3884bebb79bbde122c87f0242167c` pinned Folio
`1ab2757c1d8ef06420ef1c5253ab419ab4ea2feb`. The updated lock selects Folio main
`8568f7665ae7f15efac2321fbf5e5957ef39c2d1`. The two trees match under
`tools/Folio.ContentHost`. Changes outside that directory include Windows sandbox
permissions and WebRTC, so the new native build requires separate qualification.

The inspected Mana installation pinned Arcana `3ed63bf5cc4c36a8aff0276f9f413bcc102e7364`
and Folio `8369feed0bd96f94bd693b806584a5a63c9ec0a8` (verified executable SHA-256
`564d355513abbe3d4558c2e2ebd7bc7c4c818a7719c18dae55d301e21fa424d7`).
That broker accepts parent PID and origin arguments but rejects the newer
`--stream-events` and `--allow-private-network` flags before hello. Keep the
runtime and engine together when upgrading.

Arcana starts one headless broker per tab with `--broker --arcana-parent-pid=<pid> --stream-events`.
The stdio hello must succeed with `apiVersion=v1`, `engine.protocol=1`,
`sandboxed=true` and a boolean `networkEnabled` matching whether any origin or
private network access was requested. Closing the page sends `close`.

For the local run, extract `arcana-win-x64.zip` from [Arcana CI artifact 17848129101](https://api.github.com/repos/Yuuzulight/Arcana/actions/artifacts/17848129101)
into `artifacts/324`. The tested native broker was the base pin `1ab2757c`,
SHA-256 `c3e6ce4df20f0c12b9971c5311d7144bec1fc267256fa5695f2d277d3911efa5`.
The tests run the local Arcana API against the extracted broker. Combined qualification
uses its newly packaged broker instead.

```powershell
$env:FOLIO_GPU_WORKER='0'
$env:DOTNET_PROCESSOR_COUNT='1'
$env:ARCANA_TEST_PACKAGE=(Resolve-Path artifacts/324).Path
dotnet test tests/Arcana.Runtime.Tests -c Release -m:1 -p:ArcanaFolioOnly=true --filter FullyQualifiedName~PackagedBrokerTests -- RunConfiguration.MaxCpuCount=1
```

The fixtures check offline startup, a denied destination, loopback navigation,
a rejected unauthenticated evaluation with no title change, an authenticated
mutation, broker exit code zero, tab removal and rejection of a stale page ID.
Mana owns interactive tool approval. These tests cover the API authorization
boundary only.

### Headless approval integration

The separate Node test exercises Arcana panel `perform`, Mana `executePanel`,
the real Mana approval gate, Mana's Page API client, the local Release CLI and
the extracted native broker. It supplies a fixed session and programmatic
decisions in place of the desktop UI. With the same valid bearer throughout,
denial must return `approval_required` and leave the page blank with zero visits.
A new forced review followed by `allow-once` must produce exactly one visit
to the loopback destination. The fixture closes the page before stopping the CLI.

After the .NET test above, point `ARCANA_TEST_MANA` to a trusted Mana checkout
with its node-bot dependencies available. The local run used an isolated source
export of Mana `387650ba66fe3439dfec96102eefc3e277d4955c` with ws 8.21.1
and Node 22.23.4.

```powershell
$env:ARCANA_TEST_MANA=(Resolve-Path artifacts/324).Path # local export alongside the package
node --test --test-concurrency=1 tools/test-mana-approval.mjs
```

The verified broker for this run was also `1ab2757c`. On December 25, 2026,
[Folio CI run 51798417011](https://github.com/Yuuzulight/Folio/actions/runs/51798417011)
for `8568f766` exposed six artifacts covering render output, canvas frames,
package consumer checks and RTC interop. None was a native host package.
The latest Arcana package predated this revision. Folio's
[publish script](https://github.com/Yuuzulight/Folio/blob/8568f7665ae7f15efac2321fbf5e5957ef39c2d1/tools/publish-content-host.ps1)
requires NativeAOT and rejects managed executables. Exact-pin execution
therefore remains pending a native package.
