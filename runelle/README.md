# Arcana (Runelle 1.1.0 Native Rewrite — Draft)

Standalone native rewrite of Arcana's Folio-backed Page API v1 server, CLI, and broker supervisor built with the published **Runelle `v1.1.0`** toolchain (`edition = 2026`, `min_runelle = 1.1.0`).

Existing C# sources (`src/`), tests (`tests/`), and `panel/` remain untouched on this branch and serve as the parity oracle.

## Architecture

| File | Purpose |
| --- | --- |
| `runelle.pkg` | Runelle 1.1.0 package manifest (`edition = 2026`, `min_runelle = 1.1.0`) |
| `build.sh` | Static checks, native build (`rc4opt_3` + C11 `-O2 -Wall -Wextra -Werror`), unit tests, and 4-target cross-compile check |
| `runtime/arcana_proc_bridge.c` | Portable C11 process/OS host bridge (POSIX + Win32 Job Objects): signals, parent-PID check, bidirectional subprocess pipes, `realpath`/`cwd`/`exe_dir`/`temp_dir`/`mkdir_p`, default browser handoff |
| `src/util.runelle` | Zero-leak literal helpers, CSPRNG hex tokens (`durable` + `crypto`), path/buffer helpers |
| `src/json_raw.runelle` | Full RFC 8259 JSON parser/DOM/serializer (finite floats, exponents, UTF-16 surrogate pairs, case-insensitive lookup) |
| `src/policy.runelle` | Constant-time bearer check (`url_policy`), loopback `Origin` check, `FolioAllowedOrigins` validation, `EngineLocator.ResolveFolio`, `f<N>e-` element reference rewriting |
| `src/http_ws.runelle` | Pure-Runelle Base64 encode/decode, FIPS 180-4 SHA-1 (`Sec-WebSocket-Accept`), HTTP/1.1 parser + chunked decoder + response builders, RFC 6455 unmasked server WS framing |
| `src/broker.runelle` | `Folio.ContentHost` stdio JSON-line protocol, startup `hello` verification, history, bounded console/network logs (`256`), WS event fanout (`2`-frame drop-oldest screencast queue, `256`-event overflow Close `1011`) |
| `src/server.runelle` | Single-threaded non-blocking loopback (`127.0.0.1`) `event_loop` HTTP/1.1 + WebSocket Page API v1 server with async broker state machines |
| `src/main.runelle` | CLI (`help`, `doctor`, `api`, `run`, `snapshot`, `fallback`, `--arcana-parent-pid=N`) |

Reuses 13 Runelle `v1.1.0` stdlib modules (`mem`, `buf`, `vec`, `str`, `hashmap`, `path`, `io`, `durable`, `event_loop`, `crypto`, `url_policy`, `sandbox`, `shm_ring`) and 5 portable C11 runtimes (`portable`, `durable`, `eventloop`, `sandbox`, `synergy`).

`GET /v1/pages/{id}/screenshot` accepts an optional `?shmName=<name>[&format=rgba]` query parameter for caller-owned `R4SH` shared-memory rings, forwarding `shmName` to Folio and confirming the committed `shmSeq` via `shm_ring` (`shm_open` + `shm_seq` + `shm_close`) before returning `200 application/json` (`{ok, shmSeq, width, height, format: "rgba", bytes}`). Omitting `shmName` preserves the existing `image/png` response.

## Commands

```bash
# Static check (runelle check + runelle-pkg resolve)
bash runelle/build.sh --check

# Build standalone native binary -> runelle/target/arcana
bash runelle/build.sh

# Build & run pure-Runelle unit tests (incl. 5,000-iteration handle-leak stress loop)
bash runelle/build.sh --test

# Cross-compile codegen check (linux-x64, win64 COFF, linux-arm64 ELF, darwin-arm64 Mach-O)
bash runelle/build.sh --cross-check

# End-to-end Page API v1 + mock Folio broker suite
node --test --test-timeout=15000 runelle/tests/arcana_e2e.test.mjs

# Paired 7-trial benchmark vs .NET 10 Release Arcana.Cli
node runelle/tests/bench.mjs
```

Set `RUNELLE_HOME` if the Runelle `1.1.0` toolchain is not installed at `~/.local/runelle`.

## Verified Parity & Tests

- `bash runelle/build.sh --check`: 8/8 `.runelle` files OK, `runelle-pkg resolve` OK
- `bash runelle/build.sh`: compiles 9,386 combined lines into a `238,048 B` standalone native binary (zero Node, zero .NET, zero C warnings under `-Wall -Wextra -Werror`)
- `bash runelle/build.sh --test`: all unit tests passed (`238,048 B`, including 5,000-iteration handle-leak stress loop)
- `bash runelle/build.sh --cross-check`: 4/4 targets generated valid objects (`linux-x64` 245K, `win64` COFF 396K, `linux-arm64` ELF 415K, `darwin-arm64` Mach-O 360K)
- `node --test --test-timeout=20000 runelle/tests/arcana_e2e.test.mjs`: 9/9 passed (CLI, `FOLIO_UNSANDBOXED=1` abort, auth/origin/405, inline HTML lifecycle, password redaction, stale refs `409`, evaluate syntax fallback, `find`, `wait`, PNG screenshot, JPEG/unsupported CDP `501`, cookies/storage, loopback nav/history/`policy_refused`/`credentials.json`, WS screencast + idle-WS shutdown, WS burst overflow `1011`, broker crash `DELETE 204`, `--arcana-parent-pid` exit `130`)
- Cross-repo `Folio/runelle/tests/folio_e2e.test.mjs` verifies live `GET /v1/pages/{id}/screenshot?shmName=...&format=rgba` against Runelle `folio` and real `/dev/shm` (`4.57 ms` median vs `9.65 ms` base64 PNG / `83.21 ms` decoded RGBA over 7 paired `1280×720` trials)
- `POST /v1/pages/{id}/cdp` forwards `method` + `params`/`parameters` via broker `"cdp"` (`OP_CDP`), returning unwrapped CDP `result` JSON on `200 OK` (while preserving `501` for unsupported methods)
- Storage restore/export JS (`srv_build_storage_restore_js`, `OP_EXPORT_STORAGE`) uses `Object.keys` + indexed `for` loops and plain object assignment instead of `for..of` destructuring / `Object.entries` / `Object.fromEntries` for compatibility with Folio's Runelle JS VM (live-verified non-empty `localStorage`/`sessionStorage` restore -> `200`)
- C# external-endpoint `ApiServerTests` against live `runelle/target/arcana --allow-private-network` + Runelle `folio`: **4/4 passed, 0 failed** (1 skipped)
- C# `FolioApiBackendTests` against Runelle `folio` + Runelle `arcana`: **10/10 passed, 0 failed** (6 skipped)
- Baseline `dotnet test Arcana.slnx --no-build`: 15/15 passed, 0 failed, 38 skipped (broker-gated)
- Existing `node --test tests/panel/*.test.mjs`: 20/20 passed

## Benchmark vs .NET 10 Release (`node runelle/tests/bench.mjs`, 7 paired trials)

| Metric | Runelle `1.1.0` Native | .NET 10 Release (`Arcana.Cli.dll`) |
| --- | ---: | ---: |
| Artifact size | `214,984 B` (standalone) | `275,456 B` (app DLLs only, excl. .NET runtime) |
| Cold `doctor` startup (median) | `3.85 ms` | `81.43 ms` |
| Cold `api` time-to-ready (median) | `121.41 ms` | `314.39 ms` |
| Process RSS | `0.91 MiB` | `42.38 MiB` |
| `GET /v1/health` latency / RPS | `1.363 ms/req` (`733.8 req/s`) | `1.344 ms/req` (`744.0 req/s`) |
| `GET /v1/pages/{id}/snapshot` | `7.000 ms/req` | `3.377 ms/req` |

> Note: Snapshot latency is currently dominated by the `5 ms` `ev_poll` sleep interval because broker stdout pipe fds are polled instead of registered directly in `epoll`/`kqueue`.

## Runelle `1.2.0` Dogfooding Candidates

Identified while writing Arcana without modifying `Yuuzulight/Runelle`:
1. **Interactive bidirectional child-process pipes + process-tree kill** in `runtime-stage4-sandbox.c` (removing the need for `arcana_proc_bridge.c`).
2. **OS signal flag & PID liveness probe** (`SIGINT`/`SIGTERM`, `pid_alive`) in the portable runtime.
3. **Full RFC 8259 JSON DOM in stdlib** supporting finite floats, exponents, UTF-16 surrogate pairs, and case-insensitive object lookup (currently `stdlib/stage4/json_dom.runelle` is Int32-only).
4. **Watchable pipe fds in `event_loop`** (`epoll`/`kqueue`) so child broker stdout wakes the server immediately without a `5 ms` poll delay.
