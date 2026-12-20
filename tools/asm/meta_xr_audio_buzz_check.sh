#!/usr/bin/env bash
# Clean-room verification harness for meta_xr_audio_buzz.s (MetaXRAudioUnity.dll!sub_1800e2500).
# Verifies:
#   1. GAS-assembled bytes match Client/NativePatches/MetaXrAudioPatches.cs byte-for-byte.
#   2. Original bytes in MetaXrAudioPatches.cs match live MetaXRAudioUnity.dll at RVAs 0xE2730 & 0xE278C.
#   3. Executable x86-64 C harness running the real assembled GAS patches at exact sub_1800e2500
#      relative offsets covers IEEE-754 +-0.0/NaN/Inf/subnormal/non-zero, r14==0/partial/full reads,
#      and proves the two-cluster vanilla 46.875 Hz buzz pump is completely eliminated while live
#      crossfades, multi-block reads (256/512/1024/2048), and post-silence resumes stay lossless.
set -euo pipefail

DIR="$(cd "$(dirname "$0")" && pwd)"
DLL="${1:-${SPT_PATH:-/c/Games/SPT}/EscapeFromTarkov_Data/Plugins/x86_64/MetaXRAudioUnity.dll}"
PY="$(command -v python3 || command -v python)"
TMPDIR_WORK=$(mktemp -d)
trap 'rm -rf "$TMPDIR_WORK"' EXIT

as --64 "$DIR/meta_xr_audio_buzz.s" -o "$TMPDIR_WORK/meta_xr_audio_buzz.o"

"$PY" - "$DIR/../../Client/NativePatches/MetaXrAudioPatches.cs" "$DLL" "$TMPDIR_WORK" <<'PY'
import os, re, struct, subprocess, sys

cs_path, dll_path, work = sys.argv[1:]
obj = os.path.join(work, "meta_xr_audio_buzz.o")
bin_path = os.path.join(work, "meta_xr_audio_buzz.bin")
nm = subprocess.check_output(["nm", "-n", obj], text=True)
syms = {}
for line in nm.splitlines():
    parts = line.split()
    if len(parts) == 3:
        syms[parts[2]] = int(parts[0], 16)

subprocess.check_call(["objcopy", "-O", "binary", "-j", ".text", obj, bin_path])
data = open(bin_path, "rb").read()

ev_s, ev_e = syms["ef_metaxr_evict_patch"], syms["ef_metaxr_evict_patch_end"]
pm_s, pm_e = syms["ef_metaxr_pump_patch"], syms["ef_metaxr_pump_patch_end"]

assert ev_s == 0x00 and ev_e == 0x24, f"Expected evict patch at 0x00..0x24, got 0x{ev_s:X}..0x{ev_e:X}"
assert pm_s == 0x5C and pm_e == 0x64, f"Expected pump patch at 0x5C..0x64, got 0x{pm_s:X}..0x{pm_e:X}"

ev_bytes = data[ev_s:ev_e]
pm_bytes = data[pm_s:pm_e]
assert len(ev_bytes) == 36
assert len(pm_bytes) == 8

src = open(cs_path, encoding="utf-8").read()
def extract_array(name):
    m = re.search(rf'byte\[\]\s+{re.escape(name)}\s*=\s*\{{(.*?)\}}\s*;', src, re.S)
    assert m, f"missing byte[] {name} in MetaXrAudioPatches.cs"
    return bytes(int(x, 16) for x in re.findall(r'0x([0-9A-Fa-f]{2})\b', m.group(1)))

def extract_rva(name):
    m = re.search(rf'const\s+long\s+{re.escape(name)}\s*=\s*0x([0-9A-Fa-f]+)\s*;', src)
    assert m, f"missing const long {name} in MetaXrAudioPatches.cs"
    return int(m.group(1), 16)

assert extract_rva("EvictStarvedFadeOutRva") == 0xE2730
assert extract_rva("StopStaleWriteGenPumpRva") == 0xE278C

d = open(dll_path, "rb").read()
pe = struct.unpack_from("<I", d, 0x3C)[0]
n = struct.unpack_from("<H", d, pe + 6)[0]
osz = struct.unpack_from("<H", d, pe + 20)[0]
opt = pe + 24

def rva_to_raw(rva):
    for sec in range(n):
        vs, va, rs, rp = struct.unpack_from("<IIII", d, opt + osz + sec * 40 + 8)
        if va <= rva < va + vs:
            return rva - va + rp
    return None

ev_raw = rva_to_raw(0xE2730)
pm_raw = rva_to_raw(0xE278C)
assert ev_raw is not None and pm_raw is not None

assert extract_array("EvictStarvedFadeOutOriginal") == d[ev_raw:ev_raw + 36], \
    "EvictStarvedFadeOutOriginal differs from MetaXRAudioUnity.dll at 0xE2730"
assert extract_array("StopStaleWriteGenPumpOriginal") == d[pm_raw:pm_raw + 8], \
    "StopStaleWriteGenPumpOriginal differs from MetaXRAudioUnity.dll at 0xE278C"

assert extract_array("EvictStarvedFadeOutReplacement") == ev_bytes, \
    "EvictStarvedFadeOutReplacement differs from assembled ef_metaxr_evict_patch"
assert extract_array("StopStaleWriteGenPumpReplacement") == pm_bytes, \
    "StopStaleWriteGenPumpReplacement differs from assembled ef_metaxr_pump_patch"

# Also dump the exact unmodified 0xE2794..0xE27BA tail from MetaXRAudioUnity.dll so the C harness
# executes the real MetaXRAudioUnity.dll advance-readOffset instructions directly after Site 1!
tail_raw = rva_to_raw(0xE2794)
tail_bytes = d[tail_raw:tail_raw + 0x27]
with open(os.path.join(work, "real_tail_0xE2794.h"), "w", encoding="utf-8") as f:
    f.write("static const unsigned char REAL_TAIL_0xE2794[0x27] = {\n    ")
    f.write(", ".join(f"0x{b:02X}" for b in tail_bytes))
    f.write("\n};\n")

print("bytes OK: MetaXR EvictStarvedFadeOut (36B @ 0xE2730) & StopStaleWriteGenPump (8B @ 0xE278C) match MetaXRAudioUnity.dll & MetaXrAudioPatches.cs")
PY

cat > "$TMPDIR_WORK/_test_metaxr_buzz.c" <<'EOF'
#include <math.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <windows.h>

#include "real_tail_0xE2794.h"

extern unsigned char ef_metaxr_evict_patch[];
extern unsigned char ef_metaxr_evict_patch_end[];
extern unsigned char ef_metaxr_pump_patch[];
extern unsigned char ef_metaxr_pump_patch_end[];

typedef struct {
    void     *samplesPtr;      // +0x00
    uint64_t  pad08[3];        // +0x08..+0x1F
    uint64_t  numSamples;      // +0x20
    uint64_t  clusterRefCount; // +0x28
    uint32_t  resetGen;        // +0x30
    uint32_t  writeGen;        // +0x34
} FakeSourceBuf;

typedef struct {
    FakeSourceBuf *sourceBuf;  // +0x00
    uint32_t       resetGen;   // +0x08
    float          currentGain;// +0x0C
    float          targetGain; // +0x10
    float          fadeTime;   // +0x14
    uint64_t       readOffset; // +0x18
    uint64_t       availSamples;// +0x20
    uint32_t       lastSeenEpoch;// +0x28
    uint32_t       nextReadGen;// +0x2C
} FakeReader;

_Static_assert(sizeof(FakeReader) == 0x30, "FakeReader must be 0x30 bytes");
_Static_assert(__builtin_offsetof(FakeReader, currentGain) == 0x0C, "currentGain offset");
_Static_assert(__builtin_offsetof(FakeReader, targetGain) == 0x10, "targetGain offset");
_Static_assert(__builtin_offsetof(FakeReader, fadeTime) == 0x14, "fadeTime offset");
_Static_assert(__builtin_offsetof(FakeReader, readOffset) == 0x18, "readOffset offset");
_Static_assert(__builtin_offsetof(FakeReader, availSamples) == 0x20, "availSamples offset");
_Static_assert(__builtin_offsetof(FakeReader, nextReadGen) == 0x2C, "nextReadGen offset");
_Static_assert(__builtin_offsetof(FakeSourceBuf, writeGen) == 0x34, "writeGen offset");

// Wrapper ABI:
//   uint64_t run_patched(FakeReader *reader, FakeSourceBuf *src, uint64_t r14_samples, uint64_t enter_site1_only)
// Returns:
//   1 if evicted (landed at +0x24 = RVA 0xE2754)
//   2 if kept/next-iter (landed at +0x8B = RVA 0xE27BB)
typedef uint64_t (*RunPatchedFn)(FakeReader *reader, FakeSourceBuf *src, uint64_t r14_samples, uint64_t enter_site1_only);

static uint32_t f2u(float f) {
    uint32_t u;
    memcpy(&u, &f, 4);
    return u;
}
static float u2f(uint32_t u) {
    float f;
    memcpy(&f, &u, 4);
    return f;
}

static RunPatchedFn build_trampoline(unsigned char **outPage) {
    size_t evLen = (size_t)(ef_metaxr_evict_patch_end - ef_metaxr_evict_patch);
    size_t pmLen = (size_t)(ef_metaxr_pump_patch_end - ef_metaxr_pump_patch);
    if (evLen != 36 || pmLen != 8) {
        fprintf(stderr, "FAIL lengths ev=%zu pm=%zu\n", evLen, pmLen);
        return NULL;
    }

    unsigned char *page = (unsigned char *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
    memset(page, 0xCC, 512);

    // Put simulated sub_1800e2500 slice at page + 0x100:
    //   +0x100 (0xE2730): Site 2 (36B)
    //   +0x124 (0xE2754): evict epilogue -> mov eax, 1; jmp epilogue
    //   +0x15C (0xE278C): Site 1 (8B)
    //   +0x164 (0xE2794): exact 39B real MetaXRAudioUnity.dll advance/inc-nextReadGen tail
    //   +0x18B (0xE27BB): kept epilogue  -> mov eax, 2; jmp epilogue
    //
    // Prologue at page + 0x00:
    //   push rbx; push rbp; push rdi; push r14; push r15
    //   mov rdi, rcx       ; rdi = reader
    //   xor ebx, ebx       ; rbx = 0 (so [rdi + 8*rbx] == reader)
    //   mov rbp, rcx       ; rbp = reader
    //   mov r15, rdx       ; r15 = src
    //   mov r14, r8        ; r14 = r14_samples
    //   test r9, r9
    //   jnz  +0x15C        ; jump to Site 1 directly if enter_site1_only != 0
    //   jmp  +0x100        ; jump to Site 2
    unsigned char prolog[] = {
        0x53,                   // push rbx
        0x55,                   // push rbp
        0x57,                   // push rdi
        0x41, 0x56,             // push r14
        0x41, 0x57,             // push r15
        0x48, 0x89, 0xCF,       // mov rdi, rcx
        0x31, 0xDB,             // xor ebx, ebx
        0x48, 0x89, 0xCD,       // mov rbp, rcx
        0x49, 0x89, 0xD7,       // mov r15, rdx
        0x4D, 0x89, 0xC6,       // mov r14, r8
        0x4D, 0x85, 0xC9,       // test r9, r9
        0x0F, 0x85, 0, 0, 0, 0, // jnz site1 (patched below)
        0xE9, 0, 0, 0, 0        // jmp site2 (patched below)
    };
    memcpy(page, prolog, sizeof(prolog));
    int32_t relSite1 = (int32_t)(0x15C - (sizeof(prolog) - 5));
    int32_t relSite2 = (int32_t)(0x100 - sizeof(prolog));
    memcpy(page + sizeof(prolog) - 9, &relSite1, 4);
    memcpy(page + sizeof(prolog) - 4, &relSite2, 4);

    // Epilogue at page + 0x80:
    //   pop r15; pop r14; pop rdi; pop rbp; pop rbx; ret
    unsigned char epilog[] = { 0x41, 0x5F, 0x41, 0x5E, 0x5F, 0x5D, 0x5B, 0xC3 };
    memcpy(page + 0x80, epilog, sizeof(epilog));

    // +0x100 (0xE2730): Site 2 (36B)
    memcpy(page + 0x100, ef_metaxr_evict_patch, 36);

    // +0x124 (0xE2754): mov eax, 1; jmp page+0x80
    unsigned char evStub[] = { 0xB8, 0x01, 0x00, 0x00, 0x00, 0xE9, 0, 0, 0, 0 };
    int32_t relEv = (int32_t)(0x80 - (0x124 + 10));
    memcpy(evStub + 6, &relEv, 4);
    memcpy(page + 0x124, evStub, sizeof(evStub));

    // +0x15C (0xE278C): Site 1 (8B)
    memcpy(page + 0x15C, ef_metaxr_pump_patch, 8);

    // +0x164 (0xE2794): real 39B advance/inc-nextReadGen tail from MetaXRAudioUnity.dll
    memcpy(page + 0x164, REAL_TAIL_0xE2794, 0x27);

    // +0x18B (0xE27BB): mov eax, 2; jmp page+0x80
    unsigned char keepStub[] = { 0xB8, 0x02, 0x00, 0x00, 0x00, 0xE9, 0, 0, 0, 0 };
    int32_t relKeep = (int32_t)(0x80 - (0x18B + 10));
    memcpy(keepStub + 6, &relKeep, 4);
    memcpy(page + 0x18B, keepStub, sizeof(keepStub));

    FlushInstructionCache(GetCurrentProcess(), page, 4096);
    *outPage = page;
    return (RunPatchedFn)(void *)page;
}

typedef struct {
    FakeReader readers[4];
    uint32_t   count;
    uint32_t   epoch;
} SimCluster;

static int sim_tick_cluster(SimCluster *c, uint64_t outSamples, int patched, RunPatchedFn fn) {
    int totalReads = 0;
    uint32_t i = 0;
    while (i < c->count) {
        FakeReader *r = &c->readers[i];
        FakeSourceBuf *s = r->sourceBuf;
        if (r->resetGen != s->resetGen) {
            c->count--;
            if (i != c->count) c->readers[i] = c->readers[c->count];
            continue;
        }
        if (s->writeGen >= r->nextReadGen) {
            r->nextReadGen = s->writeGen;
            r->availSamples = s->numSamples;
        }
        uint64_t r14 = 0;
        if (s->writeGen >= r->nextReadGen) {
            uint64_t rem = r->availSamples - r->readOffset;
            r14 = outSamples < rem ? outSamples : rem;
        }
        if (r14 > 0) totalReads++;

        // Simulate MixFirst/MixAdd 50 ms fade update (exact sub_1800dd310 math: dt = r14 / 48000.0f)
        int fadingOut = (r->lastSeenEpoch < c->epoch);
        if (fadingOut && r->targetGain != 0.0f) {
            r->targetGain = 0.0f;
            r->fadeTime = 0.05f;
        }
        float dt = (float)r14 / 48000.0f;
        if (r->currentGain != r->targetGain) {
            if (dt < r->fadeTime) {
                if (r14 > 0) {
                    float step = (r->targetGain - r->currentGain) * (dt / r->fadeTime);
                    r->currentGain += step;
                    r->fadeTime -= dt;
                }
            } else {
                r->currentGain = r->targetGain;
                r->fadeTime = 0.0f;
            }
        } else {
            r->fadeTime = 0.0f;
        }

        if (patched) {
            uint64_t res = fn(r, s, r14, fadingOut ? 0 : 1);
            if (res == 1) {
                c->count--;
                if (i != c->count) c->readers[i] = c->readers[c->count];
                s->clusterRefCount--;
                continue;
            }
            if (res != 2) {
                fprintf(stderr, "FAIL unexpected trampoline result %llu\n", (unsigned long long)res);
                return -1;
            }
            i++;
        } else {
            // Exact vanilla sub_1800e2500 logic (Bug 2 + Bug 1)
            if (fadingOut && r->currentGain == 0.0f && r->targetGain == 0.0f && r->fadeTime == 0.0f) {
                c->count--;
                if (i != c->count) c->readers[i] = c->readers[c->count];
                s->clusterRefCount--;
                continue;
            }
            s->writeGen = r->nextReadGen; // BUG 1
            r->readOffset += r14;
            if (r->readOffset >= r->availSamples) {
                r->nextReadGen++;
                r->readOffset = 0;
                r->availSamples = 0;
            }
            i++;
        }
    }
    return totalReads;
}

int main(void) {
    unsigned char *page = NULL;
    RunPatchedFn fn = build_trampoline(&page);
    if (!fn) return 1;

    // -------------------------------------------------------------------------
    // 1. Direct x86-64 IEEE-754 & register test of Site 2 (0xE2730) + Site 1 (0xE278C)
    // -------------------------------------------------------------------------
    struct { uint32_t a, b, c; uint64_t r14; uint64_t exp; const char *name; } cases[] = {
        { f2u(0.75f), f2u(0.0f), f2u(0.05f), 0,    1, "starved r14==0 evicts immediately" },
        { 0x7FC00000, 0x7FC00000, 0x7FC00000, 0,   1, "starved r14==0 evicts even on NaN" },
        { 0x00000000, 0x00000000, 0x00000000, 1024,1, "r14>0 (+0,+0,+0) evicts" },
        { 0x80000000, 0x00000000, 0x80000000, 1024,1, "r14>0 (-0,+0,-0) evicts" },
        { 0x00000001, 0x00000000, 0x00000000, 1024,2, "r14>0 subnormal currentGain keeps" },
        { 0x00000000, 0x80000001, 0x00000000, 1024,2, "r14>0 neg subnormal targetGain keeps" },
        { 0x00000000, 0x00000000, 0x3D4CCCCD, 1024,2, "r14>0 nonzero fadeTime keeps" },
        { 0x7FC00000, 0x00000000, 0x00000000, 1024,2, "r14>0 qNaN currentGain keeps" },
        { 0x00000000, 0x7F800001, 0x00000000, 1024,2, "r14>0 sNaN targetGain keeps" },
        { 0x00000000, 0x00000000, 0x7F800000, 1024,2, "r14>0 +Inf fadeTime keeps" },
        { 0xFF800000, 0x00000000, 0x00000000, 1024,2, "r14>0 -Inf currentGain keeps" },
    };

    for (size_t i = 0; i < sizeof(cases) / sizeof(cases[0]); i++) {
        FakeSourceBuf src = { .numSamples = 1024, .clusterRefCount = 1, .resetGen = 1, .writeGen = 10 };
        FakeReader rdr = {
            .sourceBuf = &src, .resetGen = 1,
            .currentGain = u2f(cases[i].a), .targetGain = u2f(cases[i].b), .fadeTime = u2f(cases[i].c),
            .readOffset = 0, .availSamples = 1024, .lastSeenEpoch = 1, .nextReadGen = 10
        };
        uint64_t got = fn(&rdr, &src, cases[i].r14, 0);
        if (got != cases[i].exp) {
            fprintf(stderr, "FAIL case '%s': got=%llu exp=%llu\n", cases[i].name, (unsigned long long)got, (unsigned long long)cases[i].exp);
            return 2;
        }
        if (src.writeGen != 10) {
            fprintf(stderr, "FAIL case '%s': writeGen mutated to %u\n", cases[i].name, src.writeGen);
            return 3;
        }
        if (got == 2 && cases[i].r14 == 1024 && (rdr.nextReadGen != 11 || rdr.readOffset != 0 || rdr.availSamples != 0)) {
            fprintf(stderr, "FAIL case '%s': full read advance wrong (next=%u off=%llu avail=%llu)\n",
                cases[i].name, rdr.nextReadGen, (unsigned long long)rdr.readOffset, (unsigned long long)rdr.availSamples);
            return 4;
        }
    }

    // Direct Site 1 test: r14 == 0 must leave writeGen AND nextReadGen untouched
    {
        FakeSourceBuf src = { .numSamples = 1024, .clusterRefCount = 2, .resetGen = 1, .writeGen = 42 };
        FakeReader rdr = { .sourceBuf = &src, .resetGen = 1, .readOffset = 0, .availSamples = 0, .nextReadGen = 43 };
        uint64_t got = fn(&rdr, &src, 0, 1);
        if (got != 2 || src.writeGen != 42 || rdr.nextReadGen != 43) {
            fprintf(stderr, "FAIL Site1 r14==0: got=%llu writeGen=%u nextReadGen=%u\n", (unsigned long long)got, src.writeGen, rdr.nextReadGen);
            return 5;
        }
    }

    // Direct Site 1 test: partial read (512 of 1024) advances readOffset without bumping nextReadGen
    {
        FakeSourceBuf src = { .numSamples = 1024, .clusterRefCount = 1, .resetGen = 1, .writeGen = 42 };
        FakeReader rdr = { .sourceBuf = &src, .resetGen = 1, .readOffset = 0, .availSamples = 1024, .nextReadGen = 42 };
        uint64_t got1 = fn(&rdr, &src, 512, 1);
        if (got1 != 2 || src.writeGen != 42 || rdr.readOffset != 512 || rdr.nextReadGen != 42) {
            fprintf(stderr, "FAIL Site1 partial 1: off=%llu next=%u\n", (unsigned long long)rdr.readOffset, rdr.nextReadGen);
            return 6;
        }
        uint64_t got2 = fn(&rdr, &src, 512, 1);
        if (got2 != 2 || src.writeGen != 42 || rdr.readOffset != 0 || rdr.availSamples != 0 || rdr.nextReadGen != 43) {
            fprintf(stderr, "FAIL Site1 partial 2: off=%llu avail=%llu next=%u\n", (unsigned long long)rdr.readOffset, (unsigned long long)rdr.availSamples, rdr.nextReadGen);
            return 7;
        }
    }

    // -------------------------------------------------------------------------
    // 2. Two-cluster simulation: reproduce vanilla infinite 46.875 Hz buzz pump vs patched silence
    // -------------------------------------------------------------------------
    for (int order = 0; order < 2; order++) {
        // Test both cluster iteration orders (A then B, and B then A)
        FakeSourceBuf vSrc = { .numSamples = 1024, .clusterRefCount = 2, .resetGen = 1, .writeGen = 100 };
        SimCluster vA = { .count = 1, .epoch = 2, .readers = {{ .sourceBuf = &vSrc, .resetGen = 1, .currentGain = 0.8f, .targetGain = 0.8f, .lastSeenEpoch = 1, .nextReadGen = 101 }} };
        SimCluster vB = { .count = 1, .epoch = 2, .readers = {{ .sourceBuf = &vSrc, .resetGen = 1, .currentGain = 0.0f, .targetGain = 0.8f, .lastSeenEpoch = 2, .nextReadGen = 100 }} };
        int vReads = 0;
        for (int t = 0; t < 50; t++) {
            vReads += order == 0
                ? (sim_tick_cluster(&vA, 1024, 0, fn) + sim_tick_cluster(&vB, 1024, 0, fn))
                : (sim_tick_cluster(&vB, 1024, 0, fn) + sim_tick_cluster(&vA, 1024, 0, fn));
        }
        if (vReads < 49 || vA.count != 1 || vSrc.writeGen < 149) {
            fprintf(stderr, "FAIL vanilla repro (order=%d): expected infinite pump, got reads=%d vA.count=%u writeGen=%u\n",
                order, vReads, vA.count, vSrc.writeGen);
            return 8;
        }

        // Now run identical scenario with our assembled GAS patches!
        FakeSourceBuf pSrc = { .numSamples = 1024, .clusterRefCount = 2, .resetGen = 1, .writeGen = 100 };
        SimCluster pA = { .count = 1, .epoch = 2, .readers = {{ .sourceBuf = &pSrc, .resetGen = 1, .currentGain = 0.8f, .targetGain = 0.8f, .lastSeenEpoch = 1, .nextReadGen = 101 }} };
        SimCluster pB = { .count = 1, .epoch = 2, .readers = {{ .sourceBuf = &pSrc, .resetGen = 1, .currentGain = 0.0f, .targetGain = 0.8f, .lastSeenEpoch = 2, .nextReadGen = 100 }} };
        int pReads = 0;
        for (int t = 0; t < 50; t++) {
            pReads += order == 0
                ? (sim_tick_cluster(&pA, 1024, 1, fn) + sim_tick_cluster(&pB, 1024, 1, fn))
                : (sim_tick_cluster(&pB, 1024, 1, fn) + sim_tick_cluster(&pA, 1024, 1, fn));
        }
        if (pReads != 1 || pA.count != 0 || pSrc.clusterRefCount != 1 || pSrc.writeGen != 100) {
            fprintf(stderr, "FAIL patched (order=%d): reads=%d pA.count=%u ref=%llu writeGen=%u\n",
                order, pReads, pA.count, (unsigned long long)pSrc.clusterRefCount, pSrc.writeGen);
            return 9;
        }
    }

    // -------------------------------------------------------------------------
    // 3. Live playing source crossfade + silence-then-resume + multiple DSP block sizes
    // -------------------------------------------------------------------------
    uint64_t blockSizes[] = { 256, 512, 1024, 2048 };
    for (size_t bi = 0; bi < sizeof(blockSizes) / sizeof(blockSizes[0]); bi++) {
        uint64_t bs = blockSizes[bi];
        FakeSourceBuf src = { .numSamples = bs, .clusterRefCount = 2, .resetGen = 1, .writeGen = 1 };
        SimCluster cA = { .count = 1, .epoch = 2, .readers = {{ .sourceBuf = &src, .resetGen = 1, .currentGain = 1.0f, .targetGain = 1.0f, .lastSeenEpoch = 1, .nextReadGen = 1 }} };
        SimCluster cB = { .count = 1, .epoch = 2, .readers = {{ .sourceBuf = &src, .resetGen = 1, .currentGain = 0.0f, .targetGain = 1.0f, .lastSeenEpoch = 2, .nextReadGen = 1 }} };

        // 10 live ticks (~50ms+ fade at 48 kHz for 256 -> run 20 ticks): cA must fade out naturally and evict cleanly, cB stays active
        for (int t = 0; t < 20; t++) {
            src.writeGen++;
            int rA = sim_tick_cluster(&cA, bs, 1, fn);
            int rB = sim_tick_cluster(&cB, bs, 1, fn);
            if (rB != 1 || (t == 0 && rA != 1)) {
                fprintf(stderr, "FAIL live crossfade bs=%llu t=%d rA=%d rB=%d\n", (unsigned long long)bs, t, rA, rB);
                return 10;
            }
        }
        if (cA.count != 0 || cB.count != 1 || src.clusterRefCount != 1) {
            fprintf(stderr, "FAIL live crossfade end bs=%llu cA=%u cB=%u ref=%llu\n",
                (unsigned long long)bs, cA.count, cB.count, (unsigned long long)src.clusterRefCount);
            return 11;
        }

        // Go silent for 10 ticks -> zero reads, cB stays active, writeGen unchanged
        uint32_t wgBefore = src.writeGen;
        for (int t = 0; t < 10; t++) {
            int rB = sim_tick_cluster(&cB, bs, 1, fn);
            if (rB != 0 || src.writeGen != wgBefore) {
                fprintf(stderr, "FAIL silence bs=%llu t=%d rB=%d wg=%u/%u\n", (unsigned long long)bs, t, rB, src.writeGen, wgBefore);
                return 12;
            }
        }

        // Resume playing -> must read immediately on the very next tick!
        src.writeGen++;
        int rResume = sim_tick_cluster(&cB, bs, 1, fn);
        if (rResume != 1 || cB.count != 1) {
            fprintf(stderr, "FAIL resume bs=%llu rResume=%d cB=%u\n", (unsigned long long)bs, rResume, cB.count);
            return 13;
        }
    }

    // -------------------------------------------------------------------------
    // 4. Multi-source cluster (count==2): evicting slot 0 swaps slot 1 into slot 0 and runs it immediately
    // -------------------------------------------------------------------------
    {
        FakeSourceBuf deadSrc = { .numSamples = 1024, .clusterRefCount = 2, .resetGen = 1, .writeGen = 50 };
        FakeSourceBuf liveSrc = { .numSamples = 1024, .clusterRefCount = 1, .resetGen = 1, .writeGen = 10 };
        SimCluster c = {
            .count = 2,
            .epoch = 5,
            .readers = {
                { .sourceBuf = &deadSrc, .resetGen = 1, .currentGain = 0.8f, .targetGain = 0.8f, .lastSeenEpoch = 4, .nextReadGen = 51 },
                { .sourceBuf = &liveSrc, .resetGen = 1, .currentGain = 1.0f, .targetGain = 1.0f, .lastSeenEpoch = 5, .nextReadGen = 10 },
            }
        };
        int reads = sim_tick_cluster(&c, 1024, 1, fn);
        if (reads != 1 || c.count != 1 || c.readers[0].sourceBuf != &liveSrc
            || deadSrc.clusterRefCount != 1 || deadSrc.writeGen != 50 || liveSrc.writeGen != 10
            || c.readers[0].nextReadGen != 11) {
            fprintf(stderr, "FAIL multi-source slot0 evict: reads=%d count=%u ref=%llu wg=%u liveNext=%u\n",
                reads, c.count, (unsigned long long)deadSrc.clusterRefCount, deadSrc.writeGen, c.readers[0].nextReadGen);
            return 14;
        }
    }

    // -------------------------------------------------------------------------
    // 5. Pre-first-SourceWrite (numSamples==0, writeGen==0, nextReadGen==0): stays silent, plays on first write
    // -------------------------------------------------------------------------
    {
        FakeSourceBuf freshSrc = { .numSamples = 0, .clusterRefCount = 1, .resetGen = 0, .writeGen = 0 };
        SimCluster c = {
            .count = 1,
            .epoch = 1,
            .readers = {
                { .sourceBuf = &freshSrc, .resetGen = 0, .currentGain = 1.0f, .targetGain = 1.0f, .lastSeenEpoch = 1, .nextReadGen = 0 },
            }
        };
        for (int t = 0; t < 5; t++) {
            int r = sim_tick_cluster(&c, 1024, 1, fn);
            if (r != 0 || freshSrc.writeGen != 0 || c.readers[0].nextReadGen != 0 || c.count != 1) {
                fprintf(stderr, "FAIL pre-first-write silent t=%d r=%d wg=%u next=%u\n",
                    t, r, freshSrc.writeGen, c.readers[0].nextReadGen);
                return 15;
            }
        }
        // First SourceWrite arrives
        freshSrc.numSamples = 1024;
        freshSrc.writeGen = 1;
        int rFirst = sim_tick_cluster(&c, 1024, 1, fn);
        if (rFirst != 1 || freshSrc.writeGen != 1 || c.readers[0].nextReadGen != 2) {
            fprintf(stderr, "FAIL pre-first-write first read: r=%d wg=%u next=%u\n",
                rFirst, freshSrc.writeGen, c.readers[0].nextReadGen);
            return 16;
        }
    }

    VirtualFree(page, 0, MEM_RELEASE);
    printf("PASS ef_metaxr_evict_patch (36B @ 0xE2730) & ef_metaxr_pump_patch (8B @ 0xE278C): IEEE-754, partial/full reads, 2-cluster pump elimination, multi-source slot0 evict, pre-first-write, live crossfade & resume across 256/512/1024/2048\n");
    return 0;
}
EOF

gcc -O2 -I"$TMPDIR_WORK" "$TMPDIR_WORK/_test_metaxr_buzz.c" "$TMPDIR_WORK/meta_xr_audio_buzz.o" -o "$TMPDIR_WORK/_test_metaxr_buzz.exe"
"$TMPDIR_WORK/_test_metaxr_buzz.exe"
