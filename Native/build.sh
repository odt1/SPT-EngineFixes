#!/usr/bin/env bash
set -euo pipefail

DIR="$(cd "$(dirname "$0")" && pwd)"
cd "$DIR"

CC="${CC:-x86_64-w64-mingw32-gcc}"
STRIP="${STRIP:-x86_64-w64-mingw32-strip}"

"$CC" -std=c11 -O2 -Wall -Wextra -Werror -ffp-contract=off \
    -shared -Wl,--kill-at -static-libgcc \
    -o EngineFixesNative.dll \
    patchmem.c lodcull.c \
    -lkernel32

"$STRIP" --strip-unneeded EngineFixesNative.dll
ls -la EngineFixesNative.dll
