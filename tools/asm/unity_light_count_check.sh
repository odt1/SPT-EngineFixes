#!/usr/bin/env bash
# Clean-room verification harness for unity_light_count.s (CullLights+0x21 inline patch).
set -euo pipefail

DIR="$(cd "$(dirname "$0")" && pwd)"
DLL="${1:-${SPT_PATH:-/c/Games/SPT}/UnityPlayer.dll}"
PY="$(command -v python3 || command -v python)"
TMPDIR_WORK=$(mktemp -d)
trap 'rm -rf "$TMPDIR_WORK"' EXIT

as --64 "$DIR/unity_light_count.s" -o "$TMPDIR_WORK/unity_light_count.o"

"$PY" - "$DIR/../../Client/NativePatches/UnityLoopPatches.cs" "$DLL" "$TMPDIR_WORK" <<'PY'
import os, re, struct, subprocess, sys

cs_path, dll_path, work = sys.argv[1:]
obj = os.path.join(work, "unity_light_count.o")
bin_path = os.path.join(work, "unity_light_count.bin")
nm = subprocess.check_output(["nm", "-n", obj], text=True)
syms = {}
for line in nm.splitlines():
    parts = line.split()
    if len(parts) == 3:
        syms[parts[2]] = int(parts[0], 16)

subprocess.check_call(["objcopy", "-O", "binary", "-j", ".text", obj, bin_path])
data = open(bin_path, "rb").read()
s = syms["ef_light_count_inline"]
e = syms["ef_light_count_inline_end"]
chunk = data[s:e]
assert len(chunk) == 32, f"Expected 32 bytes, got {len(chunk)}"

src = open(cs_path, encoding="utf-8").read()
def extract_array(name):
    m = re.search(rf'byte\[\]\s+{re.escape(name)}\s*=\s*\{{(.*?)\}}\s*;', src, re.S)
    assert m, f"missing byte[] {name} in UnityLoopPatches.cs"
    return bytes(int(x, 16) for x in re.findall(r'0x([0-9A-Fa-f]{2})\b', m.group(1)))

m_rva = re.search(r'const\s+long\s+LightCountRva\s*=\s*0x([0-9A-Fa-f]+)\s*;', src)
assert m_rva and int(m_rva.group(1), 16) == 0x3FC771

d = open(dll_path, "rb").read()
pe = struct.unpack_from("<I", d, 0x3C)[0]
n = struct.unpack_from("<H", d, pe + 6)[0]
osz = struct.unpack_from("<H", d, pe + 20)[0]
opt = pe + 24
at = None
for sec in range(n):
    vs, va, rs, rp = struct.unpack_from("<IIII", d, opt + osz + sec * 40 + 8)
    if va <= 0x3FC771 < va + vs:
        at = 0x3FC771 - va + rp
        break
assert at is not None
assert extract_array("LightCountOriginal") == d[at:at + 32], "LightCountOriginal differs from UnityPlayer.dll at 0x3FC771"
assert extract_array("LightCountReplacement") == chunk, "LightCountReplacement differs from assembled ef_light_count_inline"
print(f"bytes OK: LightCount (32B @ 0x3FC771) matches UnityPlayer.dll & UnityLoopPatches.cs")
PY

cat > "$TMPDIR_WORK/_test_light_count.c" <<'EOF'
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <windows.h>

extern unsigned char ef_light_count_inline[];
extern unsigned char ef_light_count_inline_end[];

typedef struct {
    uint8_t pad[0x1C];
    uint32_t hashCount;
} FakeLightMgr;

// Build a synthetic 0x60-byte function replicating the exact relative offsets of UnityPlayer!CullLights:
//   +0x00 (corresponds to 0x3FC771): 32-byte inline patch
//   +0x20 (corresponds to 0x3FC791): return (0ULL << 32) | r14   (zero-lights branch)
//   +0x43 (corresponds to 0x3FC7B4): return (1ULL << 32) | r14   (has-lights branch)
typedef uint64_t (*LightCountFn)(FakeLightMgr *mgr);

int main(void) {
    size_t len = (size_t)(ef_light_count_inline_end - ef_light_count_inline);
    if (len != 32) {
        fprintf(stderr, "FAIL len=%zu expected 32\n", len);
        return 1;
    }

    unsigned char *page = (unsigned char *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
    memset(page, 0xCC, 256);

    // Prologue at +0x00: push r14; jmp +0x10 (to +0x14 = simulated 0x3FC771)
    // Wait: simpler! Put simulated 0x3FC771 at page+0x10, prologue at page+0x00:
    //   0x00: 41 56          push r14
    //   0x02: 45 31 c0       xor r8d, r8d
    //   0x05: 90 * 11        nop pad to 0x10
    unsigned char prolog[] = {0x41, 0x56, 0x45, 0x31, 0xC0};
    memcpy(page, prolog, sizeof(prolog));
    memset(page + sizeof(prolog), 0x90, 0x10 - sizeof(prolog));

    // Patch bytes at +0x10 (simulates 0x3FC771..0x3FC790)
    memcpy(page + 0x10, ef_light_count_inline, 32);

    // Zero branch at +0x30 (simulates 0x3FC791):
    //   mov eax, r14d; pop r14; ret
    unsigned char zero_ep[] = {0x44, 0x89, 0xF0, 0x41, 0x5E, 0xC3};
    memcpy(page + 0x30, zero_ep, sizeof(zero_ep));

    // Non-zero branch at +0x53 (simulates 0x3FC7B4 = 0x3FC771 + 0x43 -> 0x10 + 0x43 = 0x53):
    //   mov rax, 0x100000000; or rax, r14; pop r14; ret
    unsigned char nz_ep[] = {
        0x48, 0xB8, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00,
        0x4C, 0x09, 0xF0,
        0x41, 0x5E,
        0xC3
    };
    memcpy(page + 0x53, nz_ep, sizeof(nz_ep));

    LightCountFn fn = (LightCountFn)(void *)page;
    FakeLightMgr mgr;
    memset(&mgr, 0, sizeof(mgr));

    mgr.hashCount = 0;
    uint64_t r0 = fn(&mgr);
    if (r0 != 0) { fprintf(stderr, "FAIL count=0 got 0x%llx\n", (unsigned long long)r0); return 2; }

    uint32_t tests[] = {1, 7, 512, 65535, 100000};
    for (size_t i = 0; i < sizeof(tests) / sizeof(tests[0]); i++) {
        mgr.hashCount = tests[i];
        uint64_t r = fn(&mgr);
        uint64_t exp = (1ULL << 32) | tests[i];
        if (r != exp) {
            fprintf(stderr, "FAIL count=%u got 0x%llx exp 0x%llx\n", tests[i], (unsigned long long)r, (unsigned long long)exp);
            return 3;
        }
    }

    VirtualFree(page, 0, MEM_RELEASE);
    printf("PASS ef_light_count_inline (32 B exact, zero + 5 non-zero counts)\n");
    return 0;
}
EOF

gcc -O2 "$TMPDIR_WORK/_test_light_count.c" "$TMPDIR_WORK/unity_light_count.o" -o "$TMPDIR_WORK/_test_light_count.exe"
"$TMPDIR_WORK/_test_light_count.exe"
