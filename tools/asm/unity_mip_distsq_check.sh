#!/usr/bin/env bash
# Clean-room verification harness for unity_mip_distsq.s (TextureStreamingUpdateCamera+0x2BB inline bugfix).
set -euo pipefail

DIR="$(cd "$(dirname "$0")" && pwd)"
DLL="${1:-${SPT_PATH:-/c/Games/SPT}/UnityPlayer.dll}"
PY="$(command -v python3 || command -v python)"
TMPDIR_WORK=$(mktemp -d)
trap 'rm -rf "$TMPDIR_WORK"' EXIT

as --64 "$DIR/unity_mip_distsq.s" -o "$TMPDIR_WORK/unity_mip_distsq.o"

"$PY" - "$DIR/../../Client/NativePatches/UnityMipStreamingPatch.cs" "$DLL" "$TMPDIR_WORK" <<'PY'
import os, re, struct, subprocess, sys

cs_path, dll_path, work = sys.argv[1:]
obj = os.path.join(work, "unity_mip_distsq.o")
bin_path = os.path.join(work, "unity_mip_distsq.bin")
nm = subprocess.check_output(["nm", "-n", obj], text=True)
syms = {}
for line in nm.splitlines():
    parts = line.split()
    if len(parts) == 3:
        syms[parts[2]] = int(parts[0], 16)

subprocess.check_call(["objcopy", "-O", "binary", "-j", ".text", obj, bin_path])
data = open(bin_path, "rb").read()
s = syms["ef_mip_distsq_inline"]
e = syms["ef_mip_distsq_inline_end"]
chunk = data[s:e]
assert len(chunk) == 13, f"Expected 13 bytes, got {len(chunk)}"

src = open(cs_path, encoding="utf-8").read()
def extract_array(name):
    m = re.search(rf'byte\[\]\s+{re.escape(name)}\s*=\s*\{{(.*?)\}}\s*;', src, re.S)
    assert m, f"missing byte[] {name} in UnityMipStreamingPatch.cs"
    return bytes(int(x, 16) for x in re.findall(r'0x([0-9A-Fa-f]{2})\b', m.group(1)))

m_rva = re.search(r'const\s+long\s+DistSqRva\s*=\s*0x([0-9A-Fa-f]+)\s*;', src)
assert m_rva and int(m_rva.group(1), 16) == 0x66953B

d = open(dll_path, "rb").read()
pe = struct.unpack_from("<I", d, 0x3C)[0]
n = struct.unpack_from("<H", d, pe + 6)[0]
osz = struct.unpack_from("<H", d, pe + 20)[0]
opt = pe + 24
at = None
for sec in range(n):
    vs, va, rs, rp = struct.unpack_from("<IIII", d, opt + osz + sec * 40 + 8)
    if va <= 0x66953B < va + vs:
        at = 0x66953B - va + rp
        break
assert at is not None
assert extract_array("DistSqOriginal") == d[at:at + 13], "DistSqOriginal differs from UnityPlayer.dll at 0x66953B"
assert extract_array("DistSqReplacement") == chunk, "DistSqReplacement differs from assembled ef_mip_distsq_inline"
print(f"bytes OK: MipDistSq (13B @ 0x66953B) matches UnityPlayer.dll & UnityMipStreamingPatch.cs")
PY

cat > "$TMPDIR_WORK/_test_mip_distsq.c" <<'EOF'
#include <float.h>
#include <math.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <windows.h>

extern unsigned char ef_mip_distsq_inline[];
extern unsigned char ef_mip_distsq_inline_end[];

typedef struct {
    float distSq;
    uint8_t mip;
    uint8_t pad[3];
} StreamingEntry;

// Trampoline signature (Win64 ABI):
//   float run_patch(StreamingEntry *entries, int64_t texIdx, float newDistSq)
// Sets rdx = entries, rsi = texIdx, xmm6 = newDistSq, executes the 13-byte inline patch,
// and returns xmm6 so we also verify xmm6 is preserved unmodified.
typedef float (*PatchTestFn)(StreamingEntry *entries, int64_t texIdx, float newDistSq);

int main(void) {
    size_t len = (size_t)(ef_mip_distsq_inline_end - ef_mip_distsq_inline);
    if (len != 13) {
        fprintf(stderr, "FAIL len=%zu expected 13\n", len);
        return 1;
    }

    unsigned char *page = (unsigned char *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
    if (!page) {
        fprintf(stderr, "VirtualAlloc failed\n");
        return 1;
    }

    // Win64 ABI args: rcx=entries, rdx=texIdx, xmm2=newDistSq
    // Save rsi + xmm6, set rdx=rcx, rsi=rdx, xmm6=xmm2, run 13B patch, return xmm6 in xmm0.
    unsigned char prolog[] = {
        0x56,                               // push rsi
        0x48, 0x83, 0xEC, 0x10,             // sub rsp, 16
        0x0F, 0x11, 0x34, 0x24,             // movups [rsp], xmm6
        0x48, 0x89, 0xD6,                   // mov rsi, rdx (texIdx)
        0x48, 0x89, 0xCA,                   // mov rdx, rcx (entries)
        0x0F, 0x28, 0xF2,                   // movaps xmm6, xmm2 (newDistSq)
    };
    unsigned char epilog[] = {
        0x0F, 0x28, 0xC6,                   // movaps xmm0, xmm6 (return preserved xmm6)
        0x0F, 0x10, 0x34, 0x24,             // movups xmm6, [rsp]
        0x48, 0x83, 0xC4, 0x10,             // add rsp, 16
        0x5E,                               // pop rsi
        0xC3                                // ret
    };

    size_t off = 0;
    memcpy(page + off, prolog, sizeof(prolog)); off += sizeof(prolog);
    memcpy(page + off, ef_mip_distsq_inline, 13); off += 13;
    memcpy(page + off, epilog, sizeof(epilog));

    PatchTestFn fn = (PatchTestFn)(void *)page;
    StreamingEntry entries[4];
    for (int i = 0; i < 4; i++) {
        entries[i].distSq = FLT_MAX;
        entries[i].mip = 2;
        entries[i].pad[0] = 0xAA;
        entries[i].pad[1] = 0xBB;
        entries[i].pad[2] = 0xCC;
    }

    // 1. First update from FLT_MAX -> close weapon attachment (distSq = 0.25)
    float ret1 = fn(entries, 1, 0.25f);
    if (entries[1].distSq != 0.25f || ret1 != 0.25f || entries[1].mip != 2) {
        fprintf(stderr, "FAIL close from FLT_MAX: dist=%f ret=%f mip=%u\n", entries[1].distSq, ret1, entries[1].mip);
        return 2;
    }

    // 2. Distant bot later in same slice/camera (distSq = 40000.0) MUST NOT overwrite 0.25!
    float ret2 = fn(entries, 1, 40000.0f);
    if (entries[1].distSq != 0.25f || ret2 != 40000.0f) {
        fprintf(stderr, "FAIL distant overwrite: dist=%f ret=%f\n", entries[1].distSq, ret2);
        return 3;
    }

    // 3. Even closer camera (inside AABB, distSq = 0.0) MUST update from 0.25 -> 0.0!
    float ret3 = fn(entries, 1, 0.0f);
    if (entries[1].distSq != 0.0f || ret3 != 0.0f) {
        fprintf(stderr, "FAIL closer zero update: dist=%f ret=%f\n", entries[1].distSq, ret3);
        return 4;
    }

    // 4. Far-then-close on another index (index 3: FLT_MAX -> 900.0 -> 4.0 -> 100.0 => 4.0)
    fn(entries, 3, 900.0f);
    if (entries[3].distSq != 900.0f) { fprintf(stderr, "FAIL far init\n"); return 5; }
    fn(entries, 3, 4.0f);
    if (entries[3].distSq != 4.0f) { fprintf(stderr, "FAIL far->close\n"); return 6; }
    fn(entries, 3, 100.0f);
    if (entries[3].distSq != 4.0f) { fprintf(stderr, "FAIL close->mid\n"); return 7; }

    // 5. NaN newDistSq must preserve existing valid distSq (SSE minss returns src when dst is NaN)
    fn(entries, 3, NAN);
    if (entries[3].distSq != 4.0f) { fprintf(stderr, "FAIL NaN guard: got %f\n", entries[3].distSq); return 8; }

    // 6. Neighbor entries untouched
    if (entries[0].distSq != FLT_MAX || entries[2].distSq != FLT_MAX) {
        fprintf(stderr, "FAIL neighbor clobbered\n");
        return 9;
    }

    VirtualFree(page, 0, MEM_RELEASE);
    printf("MipDistSq runtime tests PASSED (FLT_MAX init, close->far preserved, far->close updated, zero, NaN guard, xmm6 preserved)\n");
    return 0;
}
EOF

gcc -O2 "$TMPDIR_WORK/_test_mip_distsq.c" "$TMPDIR_WORK/unity_mip_distsq.o" -o "$TMPDIR_WORK/_test_mip_distsq.exe"
"$TMPDIR_WORK/_test_mip_distsq.exe"
