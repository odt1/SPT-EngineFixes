#!/usr/bin/env bash
set -euo pipefail

DIR="$(cd "$(dirname "$0")" && pwd)"
cd "$DIR"

if [[ -z "${CC:-}" ]]; then
    if [[ -x "/c/msys64/ucrt64/bin/gcc" ]]; then
        export PATH="/c/msys64/ucrt64/bin:$PATH"
        CC="/c/msys64/ucrt64/bin/gcc"
    elif command -v x86_64-w64-mingw32-gcc >/dev/null 2>&1; then
        CC="x86_64-w64-mingw32-gcc"
    else
        CC="gcc"
    fi
fi

if [[ -z "${STRIP:-}" ]]; then
    if [[ -x "/c/msys64/ucrt64/bin/strip" ]]; then
        STRIP="/c/msys64/ucrt64/bin/strip"
    elif command -v x86_64-w64-mingw32-strip >/dev/null 2>&1; then
        STRIP="x86_64-w64-mingw32-strip"
    else
        STRIP="strip"
    fi
fi

if ! printf '#include <stdio.h>\n' | "$CC" -dM -E - | grep -q '_UCRT'; then
    echo "ERROR: $CC does not target UCRT (_UCRT not defined); use MSYS2 UCRT64 gcc." >&2
    exit 1
fi

"$CC" -std=c11 -O2 -Wall -Wextra -Werror -ffp-contract=off \
    -shared -Wl,--kill-at -static-libgcc \
    -o EngineFixesNative.dll \
    patchmem.c lodcull.c lodloop.c dxgi_vram.c mipcombine.c mipupdate.c jitprof.c monotypehash.c botkernels.c \
    -lkernel32

"$STRIP" --strip-unneeded EngineFixesNative.dll

if command -v objdump >/dev/null 2>&1; then
    if objdump -p EngineFixesNative.dll | grep -qi 'msvcrt\.dll'; then
        echo "ERROR: EngineFixesNative.dll unexpectedly links msvcrt.dll!" >&2
        exit 1
    fi
fi

ls -la EngineFixesNative.dll
