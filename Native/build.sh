#!/usr/bin/env bash
set -euo pipefail

DIR="$(cd "$(dirname "$0")" && pwd)"
cd "$DIR"

if [[ -z "${CC:-}" ]]; then
    if command -v x86_64-w64-mingw32-gcc >/dev/null 2>&1; then
        CC="x86_64-w64-mingw32-gcc"
    else
        CC="gcc"
    fi
fi

if [[ -z "${STRIP:-}" ]]; then
    if command -v x86_64-w64-mingw32-strip >/dev/null 2>&1; then
        STRIP="x86_64-w64-mingw32-strip"
    else
        STRIP="strip"
    fi
fi

"$CC" -std=c11 -O2 -Wall -Wextra -Werror -ffp-contract=off \
    -shared -Wl,--kill-at -static-libgcc \
    -o EngineFixesNative.dll \
    patchmem.c lodcull.c \
    -lkernel32

"$STRIP" --strip-unneeded EngineFixesNative.dll
ls -la EngineFixesNative.dll
