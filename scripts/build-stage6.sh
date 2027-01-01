#!/usr/bin/env bash
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
S6_DIR="$REPO_ROOT/runelle/stage6"
OUT_DIR="$REPO_ROOT/runelle/target/stage6"
CC="${CC:-gcc}"

MODE="test"
if [[ "${1:-}" == "--build-only" ]]; then
  MODE="build"
elif [[ "${1:-}" == "--cross-check" ]]; then
  MODE="cross"
fi

# Locate Stage-6c compiler binary (no hardcoded user home paths)
RC6_BIN="${RC6_BIN:-${RC6:-}}"
if [[ -z "$RC6_BIN" ]]; then
  if [[ -x "/tmp/rc6_shared/rc6_3" ]]; then
    RC6_BIN="/tmp/rc6_shared/rc6_3"
  elif [[ -n "${RUNELLE_HOME:-}" && -x "$RUNELLE_HOME/bin/rc6_3" ]]; then
    RC6_BIN="$RUNELLE_HOME/bin/rc6_3"
  elif [[ -x "$HOME/.local/runelle/bin/rc6_3" ]]; then
    RC6_BIN="$HOME/.local/runelle/bin/rc6_3"
  elif command -v rc6_3 >/dev/null 2>&1; then
    RC6_BIN="$(command -v rc6_3)"
  else
    echo "error: Stage-6c compiler rc6_3 not found (set RC6_BIN or build /tmp/rc6_shared/rc6_3)" >&2
    exit 1
  fi
fi

mkdir -p "$OUT_DIR"

# Locate or compile runtime-stage6-vheap.o
RT6_OBJ="${RT6_OBJ:-}"
if [[ -z "$RT6_OBJ" ]]; then
  if [[ -f "/tmp/rc6_shared/runtime-stage6-vheap.o" ]]; then
    RT6_OBJ="/tmp/rc6_shared/runtime-stage6-vheap.o"
  else
    RT6_SRC="${RT6_SRC:-}"
    if [[ -z "$RT6_SRC" ]]; then
      for cand in \
        "${RUNELLE_HOME:-$HOME/.local/runelle}/runtime/runtime-stage6-vheap.c" \
        "$REPO_ROOT/../Runelle/bootstrap/linux/x64/stage6/runtime-stage6-vheap.c"; do
        if [[ -f "$cand" ]]; then
          RT6_SRC="$cand"
          break
        fi
      done
    fi
    if [[ -z "$RT6_SRC" || ! -f "$RT6_SRC" ]]; then
      echo "error: runtime-stage6-vheap.o / runtime-stage6-vheap.c not found (set RT6_OBJ or RT6_SRC)" >&2
      exit 1
    fi
    RT6_OBJ="$OUT_DIR/runtime-stage6-vheap.o"
    echo "[stage6] compiling $RT6_SRC -> $RT6_OBJ..."
    "$CC" -std=c11 -O2 -Wall -Wextra -Werror -Wpedantic -c "$RT6_SRC" -o "$RT6_OBJ"
  fi
fi

echo "[stage6] compiler: $RC6_BIN"
echo "[stage6] runtime:  $RT6_OBJ"

# 1. Separate compilation of library modules (.o + content-hashed RMI1 .rmi)
for mod in policy_s6 json_s6 http_ws_s6; do
  echo "[stage6] compiling $mod.runelle (--lib --emit-rmi)..."
  "$RC6_BIN" "$S6_DIR/$mod.runelle" --lib --emit-rmi "$OUT_DIR/$mod.rmi" -o "$OUT_DIR/$mod.o"
  head -n 1 "$OUT_DIR/$mod.rmi" | grep -qx "RMI1"
done

# Verify expected RMI1 interface exports
grep -q "^ENUM Decision 3 Allow:0:void Deny:1:i64 Prompt:2:i64$" "$OUT_DIR/policy_s6.rmi"
grep -q "^SERVICE PolicyAudit 1 " "$OUT_DIR/policy_s6.rmi"
grep -q "^ENUM JsonRes 2 Ok:0:i64 Err:1:i64$" "$OUT_DIR/json_s6.rmi"
grep -q "^STRUCT CdpFrameHdr 8 " "$OUT_DIR/json_s6.rmi"
grep -q "^STRUCT FrameHdr 7 " "$OUT_DIR/http_ws_s6.rmi"
grep -q "^STRUCT HttpReqHdr 8 " "$OUT_DIR/http_ws_s6.rmi"

if [[ "$MODE" == "cross" ]]; then
  echo "[stage6] cross-target codegen check (x64-elf, win64-coff, arm64-elf, arm64-macho)..."
  for tgt in x64-elf win64-coff arm64-elf arm64-macho; do
    "$RC6_BIN" "$S6_DIR/policy_s6.runelle" --lib --target "$tgt" -o "$OUT_DIR/policy_s6.$tgt.o"
    "$RC6_BIN" "$S6_DIR/json_s6.runelle" --lib --target "$tgt" -o "$OUT_DIR/json_s6.$tgt.o"
    "$RC6_BIN" "$S6_DIR/http_ws_s6.runelle" --lib --target "$tgt" -o "$OUT_DIR/http_ws_s6.$tgt.o"
    test -s "$OUT_DIR/policy_s6.$tgt.o"
    test -s "$OUT_DIR/json_s6.$tgt.o"
    test -s "$OUT_DIR/http_ws_s6.$tgt.o"
  done
  echo "[stage6] all 4 cross-OS targets emitted cleanly."
  exit 0
fi

# 2. Compile test driver importing all 3 .rmi interfaces
echo "[stage6] compiling arcana_s6_test.runelle (--import-rmi x3)..."
"$RC6_BIN" "$S6_DIR/arcana_s6_test.runelle" \
  --import-rmi "$OUT_DIR/policy_s6.rmi" \
  --import-rmi "$OUT_DIR/json_s6.rmi" \
  --import-rmi "$OUT_DIR/http_ws_s6.rmi" \
  -o "$OUT_DIR/arcana_s6_test.o"

# 3. Link standalone native Stage-6c executable
echo "[stage6] linking $OUT_DIR/arcana_s6_test..."
"$CC" -no-pie \
  "$OUT_DIR/policy_s6.o" \
  "$OUT_DIR/json_s6.o" \
  "$OUT_DIR/http_ws_s6.o" \
  "$OUT_DIR/arcana_s6_test.o" \
  "$RT6_OBJ" \
  -Wl,-z,noexecstack \
  -o "$OUT_DIR/arcana_s6_test"
chmod +x "$OUT_DIR/arcana_s6_test"
echo "[stage6] OK: $OUT_DIR/arcana_s6_test ($(wc -c < "$OUT_DIR/arcana_s6_test") bytes)"

if [[ "$MODE" == "test" ]]; then
  echo "[stage6] running $OUT_DIR/arcana_s6_test..."
  "$OUT_DIR/arcana_s6_test"
fi
