#!/bin/bash
# Checks MonoRuntimePatches.GcDirty: its GcDirtyOriginal matches mono-2.0-bdwgc.dll at RVA 0x4E5490,
# its GcDirtyPatched matches the assembled 25-byte read-before-CAS fast path, and the replacement
# executes cleanly on a fake GC_dirty_inner targeting a 32768-word dirty bitmap - both in a
# single-thread exhaustive 64-bit check and an 8-thread concurrent stress test with periodic
# stop-the-world bitmap resets. Works on Windows MSYS2 UCRT64 and Linux x86-64 (needs as, objcopy,
# nm, gcc, python3/python).
# usage: gc_dirty_check.sh [path to mono-2.0-bdwgc.dll, default $SPT_PATH/MonoBleedingEdge/EmbedRuntime/mono-2.0-bdwgc.dll]
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
dll=${1:-${SPT_PATH:-/c/Games/SPT}/MonoBleedingEdge/EmbedRuntime/mono-2.0-bdwgc.dll}
py=$(command -v python3 || command -v python)
t=$(mktemp -d); trap 'rm -rf "$t"' EXIT

# 1. Assemble the 25-byte replacement tail with GNU as + objcopy.
cat > "$t/gc_dirty.s" <<'EOF'
.intel_syntax noprefix
.text
.globl patch_start, patch_end
patch_start:
    mov  rax, qword ptr [r9+rdx*8]
.Lretry:
    mov  rcx, rax
    bts  rcx, r8
    jc   .Ldone
    lock cmpxchg qword ptr [r9+rdx*8], rcx
    jne  .Lretry
.Ldone:
    ret
    nop
    nop
    nop
patch_end:
EOF

as --64 -o "$t/r.o" "$t/gc_dirty.s"
objcopy -O binary -j .text "$t/r.o" "$t/asm.bin"
nm "$t/r.o" > "$t/nm.txt"
objdump -d -M intel "$t/r.o"

# 2. Verify MonoRuntimePatches.cs byte arrays against mono-2.0-bdwgc.dll and the assembled snippet.
"$py" - "$here/../../Client/NativePatches/MonoRuntimePatches.cs" "$dll" "$t/asm.bin" "$t/nm.txt" "$t/bytes.h" <<'EOF'
import re, struct, sys

cs, dll_path, asm_path, nm_path, out_h = sys.argv[1:]

syms = {}
for line in open(nm_path, encoding='utf-8'):
    parts = line.split()
    if len(parts) >= 3:
        syms[parts[-1]] = int(parts[0], 16)
assert 'patch_start' in syms and 'patch_end' in syms, f'missing patch symbols in nm output: {syms}'
start_off, end_off = syms['patch_start'], syms['patch_end']
raw_asm = open(asm_path, 'rb').read()
assert end_off - start_off == 25, f'assembled length {end_off - start_off}, want 25'
assert len(raw_asm) >= end_off, f'asm.bin truncated: {len(raw_asm)} < {end_off}'
# PE-COFF pads .text to 16-byte alignment with 0x90 NOPs; ensure nothing unexpected follows patch_end.
assert all(b == 0x90 for b in raw_asm[end_off:]), f'unexpected trailing bytes after patch_end: {raw_asm[end_off:].hex()}'
asm_bytes = raw_asm[start_off:end_off]

src = open(cs, encoding='utf-8').read()
m = re.search(r'const\s+long\s+GcDirtyRva\s*=\s*(0x[0-9A-Fa-f]+)\s*;', src)
assert m, 'could not parse GcDirtyRva declaration in MonoRuntimePatches.cs'
rva = int(m.group(1), 16)
assert rva == 0x4E5490, f'unexpected RVA {hex(rva)}, want 0x4E5490'

def extract_array(name):
    am = re.search(rf'byte\[\]\s+{re.escape(name)}\s*=\s*(?:new\s+byte\[\]\s*)?\{{(.*?)\}}\s*;', src, re.S)
    assert am, f'could not find byte[] {name} in MonoRuntimePatches.cs'
    return bytes(int(x, 16) for x in re.findall(r'0x([0-9A-Fa-f]{2})\b', am.group(1)))

original = extract_array('GcDirtyOriginal')
replacement = extract_array('GcDirtyPatched')
assert len(original) == 25, f'GcDirtyOriginal length {len(original)}, want 25'
assert len(replacement) == 25, f'GcDirtyPatched length {len(replacement)}, want 25'

d = open(dll_path, 'rb').read()
e = struct.unpack_from('<I', d, 0x3C)[0]
n = struct.unpack_from('<H', d, e + 6)[0]
osz = struct.unpack_from('<H', d, e + 20)[0]
opt = e + 24
at = None
for s in range(n):
    vs, va, rs, rp = struct.unpack_from('<IIII', d, opt + osz + s * 40 + 8)
    if va <= rva < va + vs:
        at = rva - va + rp
        break
assert at is not None, f'RVA {hex(rva)} not mapped in PE sections of {dll_path}'
dll_bytes = d[at:at + 25]
assert dll_bytes == original, f'OriginalBytes differ from {dll_path} at {hex(rva)}: dll={dll_bytes.hex()} cs={original.hex()}'
assert replacement == asm_bytes, f'PatchedBytes differ from assembled bytes: cs={replacement.hex()} asm={asm_bytes.hex()}'

with open(out_h, 'w', encoding='utf-8') as f:
    f.write('static const unsigned char patched_tail[25] = {%s};\n' % ', '.join(f'0x{b:02X}' for b in replacement))
print('assembled 25 bytes:', ', '.join(f'0x{b:02X}' for b in asm_bytes))
print(f'bytes OK: Original matches DLL at 0x{rva:X} ({len(original)}B), Replacement matches assembled snippet ({len(replacement)}B)')
EOF

# 3. Build and run native C verification harness (single-thread exhaustive + 8-thread concurrent stress).
cat > "$t/run.c" <<'EOF'
#ifndef _WIN32
#define _GNU_SOURCE
#endif
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#ifdef _WIN32
#include <windows.h>
#include <process.h>
#else
#include <sys/mman.h>
#include <pthread.h>
#endif
#include "bytes.h"

#define BITMAP_WORDS 32768
#define NUM_THREADS  8
#define NUM_ROUNDS   200

typedef void (__attribute__((ms_abi)) *gc_dirty_fn)(void *ptr);

static uint64_t dirty_bits[BITMAP_WORDS];
static gc_dirty_fn dirty_fn;

typedef struct {
#ifdef _WIN32
    CRITICAL_SECTION lock;
    CONDITION_VARIABLE cond;
#else
    pthread_mutex_t lock;
    pthread_cond_t cond;
#endif
    int count;
    int waiting;
    int generation;
} barrier_t;

static void barrier_init(barrier_t *b, int count)
{
#ifdef _WIN32
    InitializeCriticalSection(&b->lock);
    InitializeConditionVariable(&b->cond);
#else
    pthread_mutex_init(&b->lock, NULL);
    pthread_cond_init(&b->cond, NULL);
#endif
    b->count = count;
    b->waiting = 0;
    b->generation = 0;
}

static void barrier_destroy(barrier_t *b)
{
#ifdef _WIN32
    DeleteCriticalSection(&b->lock);
#else
    pthread_mutex_destroy(&b->lock);
    pthread_cond_destroy(&b->cond);
#endif
}

static void barrier_wait(barrier_t *b)
{
#ifdef _WIN32
    EnterCriticalSection(&b->lock);
    int gen = b->generation;
    if (++b->waiting == b->count) {
        b->waiting = 0;
        b->generation++;
        WakeAllConditionVariable(&b->cond);
    } else {
        while (b->generation == gen)
            SleepConditionVariableCS(&b->cond, &b->lock, INFINITE);
    }
    LeaveCriticalSection(&b->lock);
#else
    pthread_mutex_lock(&b->lock);
    int gen = b->generation;
    if (++b->waiting == b->count) {
        b->waiting = 0;
        b->generation++;
        pthread_cond_broadcast(&b->cond);
    } else {
        while (b->generation == gen)
            pthread_cond_wait(&b->cond, &b->lock);
    }
    pthread_mutex_unlock(&b->lock);
#endif
}

static inline void *make_ptr(uint32_t word_idx, uint32_t bit_idx, uint64_t salt)
{
    /* Mirrors GC_dirty_inner's addressing: bit_index = (ptr >> 12) & 0x1FFFFF,
       word_idx = bit_index >> 6, bit_idx = bit_index & 63. Non-zero upper and lower
       bits verify masking matches mono-2.0-bdwgc.dll. */
    uint64_t high = (0x00007FF400000000ULL | ((salt & 0x3FFULL) << 33));
    uint64_t page = (((uint64_t)(word_idx & 0x7FFFU) << 6) | (uint64_t)(bit_idx & 63U)) << 12;
    uint64_t low  = (salt * 131U + 17U) & 0xFFFULL;
    return (void *)(uintptr_t)(high | page | low);
}

static uint8_t *build_fake_gc_dirty(void)
{
    /* Exact GC_dirty_inner prologue from mono-2.0-bdwgc.dll RVA 0x4E5470..0x4E548F,
       with `lea r9, [rip+disp32]` replaced by `movabs r9, &dirty_bits[0]` so dirty_bits
       can live anywhere in the 64-bit address space, followed by the 25-byte replacement tail. */
    uint8_t code[64];
    size_t pos = 0;
    uint64_t base = (uint64_t)(uintptr_t)dirty_bits;

    /* mov r8, rcx */
    code[pos++] = 0x4C; code[pos++] = 0x8B; code[pos++] = 0xC1;
    /* movabs r9, dirty_bits */
    code[pos++] = 0x49; code[pos++] = 0xB9;
    memcpy(&code[pos], &base, sizeof base);
    pos += sizeof base;
    /* shr r8, 0x0C */
    code[pos++] = 0x49; code[pos++] = 0xC1; code[pos++] = 0xE8; code[pos++] = 0x0C;
    /* and r8d, 0x1FFFFF */
    code[pos++] = 0x41; code[pos++] = 0x81; code[pos++] = 0xE0;
    code[pos++] = 0xFF; code[pos++] = 0xFF; code[pos++] = 0x1F; code[pos++] = 0x00;
    /* mov edx, r8d */
    code[pos++] = 0x41; code[pos++] = 0x8B; code[pos++] = 0xD0;
    /* shr rdx, 6 */
    code[pos++] = 0x48; code[pos++] = 0xC1; code[pos++] = 0xEA; code[pos++] = 0x06;
    /* and r8d, 0x3F */
    code[pos++] = 0x41; code[pos++] = 0x83; code[pos++] = 0xE0; code[pos++] = 0x3F;
    /* 25-byte replacement tail */
    memcpy(&code[pos], patched_tail, sizeof patched_tail);
    pos += sizeof patched_tail;

#ifdef _WIN32
    uint8_t *buf = (uint8_t *)VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!buf) { fprintf(stderr, "FAIL: VirtualAlloc failed\n"); exit(1); }
    memcpy(buf, code, pos);
    DWORD old_prot = 0;
    if (!VirtualProtect(buf, 4096, PAGE_EXECUTE_READ, &old_prot)) {
        fprintf(stderr, "FAIL: VirtualProtect failed\n");
        exit(1);
    }
    FlushInstructionCache(GetCurrentProcess(), buf, 4096);
    return buf;
#else
    uint8_t *buf = (uint8_t *)mmap(NULL, 4096, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    if (buf == MAP_FAILED) { fprintf(stderr, "FAIL: mmap failed\n"); exit(1); }
    memcpy(buf, code, pos);
    if (mprotect(buf, 4096, PROT_READ | PROT_EXEC) != 0) {
        fprintf(stderr, "FAIL: mprotect failed\n");
        exit(1);
    }
    return buf;
#endif
}

static void free_fake_gc_dirty(uint8_t *buf)
{
#ifdef _WIN32
    VirtualFree(buf, 0, MEM_RELEASE);
#else
    munmap(buf, 4096);
#endif
}

static int run_single_thread_tests(void)
{
    static const uint32_t sample_words[] = { 0, 1, 2, 7, 63, 64, 511, 1024, 16383, 16384, 32766, 32767 };
    const size_t n_words = sizeof sample_words / sizeof sample_words[0];

    /* 1a. Isolated bit accuracy + idempotent already-set fast path across all 64 bit positions. */
    for (size_t wi = 0; wi < n_words; wi++) {
        uint32_t w = sample_words[wi];
        memset(dirty_bits, 0, sizeof dirty_bits);
        for (uint32_t b = 0; b < 64; b++) {
            dirty_bits[w] = 0;
            uint64_t expect = 1ULL << b;
            dirty_fn(make_ptr(w, b, wi * 64U + b));
            if (dirty_bits[w] != expect) {
                fprintf(stderr, "FAIL single-bit word=%u bit=%u: got 0x%016llX want 0x%016llX\n",
                        w, b, (unsigned long long)dirty_bits[w], (unsigned long long)expect);
                return 1;
            }
            /* Repeat on already-set bit (takes jc .Ldone fast path). */
            dirty_fn(make_ptr(w, b, wi * 64U + b + 999U));
            if (dirty_bits[w] != expect) {
                fprintf(stderr, "FAIL repeat single-bit word=%u bit=%u: got 0x%016llX want 0x%016llX\n",
                        w, b, (unsigned long long)dirty_bits[w], (unsigned long long)expect);
                return 1;
            }
            if (w > 0 && dirty_bits[w - 1] != 0) {
                fprintf(stderr, "FAIL neighbor disturbed at word=%u-1\n", w);
                return 1;
            }
            if (w + 1 < BITMAP_WORDS && dirty_bits[w + 1] != 0) {
                fprintf(stderr, "FAIL neighbor disturbed at word=%u+1\n", w);
                return 1;
            }
        }
        /* Ensure no stray word anywhere in dirty_bits was modified. */
        dirty_bits[w] = 0;
        for (uint32_t k = 0; k < BITMAP_WORDS; k++) {
            if (dirty_bits[k] != 0) {
                fprintf(stderr, "FAIL stray write at word=%u while testing word=%u: 0x%016llX\n",
                        k, w, (unsigned long long)dirty_bits[k]);
                return 1;
            }
        }
    }

    /* 1b. Cumulative set + re-hit of all previously set bits in each sample word. */
    for (size_t wi = 0; wi < n_words; wi++) {
        uint32_t w = sample_words[wi];
        memset(dirty_bits, 0, sizeof dirty_bits);
        uint64_t expect = 0;
        for (uint32_t b = 0; b < 64; b++) {
            dirty_fn(make_ptr(w, b, b));
            expect |= (1ULL << b);
            if (dirty_bits[w] != expect) {
                fprintf(stderr, "FAIL cumulative word=%u bit=%u: got 0x%016llX want 0x%016llX\n",
                        w, b, (unsigned long long)dirty_bits[w], (unsigned long long)expect);
                return 1;
            }
            /* Re-hit already-set bits 0..b to confirm fast path preserves all bits. */
            for (uint32_t prev = 0; prev <= b; prev++) {
                dirty_fn(make_ptr(w, prev, prev + 123U));
            }
            if (dirty_bits[w] != expect) {
                fprintf(stderr, "FAIL cumulative re-hit word=%u bit=%u: got 0x%016llX want 0x%016llX\n",
                        w, b, (unsigned long long)dirty_bits[w], (unsigned long long)expect);
                return 1;
            }
        }
        if (dirty_bits[w] != UINT64_MAX) {
            fprintf(stderr, "FAIL cumulative final word=%u: got 0x%016llX\n", w, (unsigned long long)dirty_bits[w]);
            return 1;
        }
    }

    /* 1c. Full-range sweep across all 32,768 words + fast-path repeat sweep. */
    memset(dirty_bits, 0, sizeof dirty_bits);
    for (uint32_t w = 0; w < BITMAP_WORDS; w++) {
        uint32_t b = (w * 13U + 5U) & 63U;
        dirty_fn(make_ptr(w, b, w));
    }
    for (uint32_t w = 0; w < BITMAP_WORDS; w++) {
        uint32_t b = (w * 13U + 5U) & 63U;
        dirty_fn(make_ptr(w, b, w + 7U));
        uint64_t expect = 1ULL << b;
        if (dirty_bits[w] != expect) {
            fprintf(stderr, "FAIL full sweep word=%u: got 0x%016llX want 0x%016llX\n",
                    w, (unsigned long long)dirty_bits[w], (unsigned long long)expect);
            return 1;
        }
    }

    printf("OK single-thread: exhaustive 0..63 bits across %zu sample words + full %d-word sweep passed\n",
           n_words, BITMAP_WORDS);
    return 0;
}

static barrier_t start_barrier;
static barrier_t end_barrier;
static barrier_t reset_barrier;
static volatile int stress_failed = 0;
static uint64_t thread_calls[NUM_THREADS];

static void worker_body(int tid)
{
    uint64_t calls = 0;
    for (int r = 0; r < NUM_ROUNDS; r++) {
        uint32_t w_hot = ((uint32_t)r * 32U) & 0x7FFFU;
        uint32_t w_ov  = (w_hot + 1U) & 0x7FFFU;

        /* Synchronize start of round so all 8 threads hammer the fresh zeroed words together. */
        barrier_wait(&start_barrier);

        /* Zone 1: Hot single-word disjoint bits (all 8 threads set distinct 8-bit slices of w_hot,
           maximizing lock cmpxchg contention and jne .Lretry retries; subsequent passes hit fast path). */
        for (int pass = 0; pass < 16; pass++) {
            for (uint32_t j = 0; j < 8; j++) {
                uint32_t bit = (uint32_t)tid * 8U + j;
                dirty_fn(make_ptr(w_hot, bit, (uint64_t)r * 17U + (uint64_t)pass));
                calls++;
            }
        }

        /* Zone 2: Overlapping bits on w_ov (all 8 threads race on the same 64 bits in permuted order,
           exercising CAS-fail -> retry -> bts CF=1 -> jc .Ldone). */
        for (int pass = 0; pass < 2; pass++) {
            for (uint32_t i = 0; i < 64; i++) {
                uint32_t bit = (i * 5U + (uint32_t)tid * 11U + (uint32_t)pass * 3U) & 63U;
                dirty_fn(make_ptr(w_ov, bit, (uint64_t)r + i));
                calls++;
            }
        }

        /* Zone 3: 16 consecutive words (2 cache lines), striped disjoint bits (tid + 8*j) across
           all 8 threads for 3 passes. */
        for (int pass = 0; pass < 3; pass++) {
            for (uint32_t k = 0; k < 16; k++) {
                uint32_t w = (w_hot + 2U + k) & 0x7FFFU;
                for (uint32_t j = 0; j < 8; j++) {
                    uint32_t bit = (uint32_t)tid + j * 8U;
                    dirty_fn(make_ptr(w, bit, (uint64_t)r + k + (uint64_t)pass));
                    calls++;
                }
            }
        }

        /* Stop-the-world barrier mimicking GC_read_dirty: verify zero lost bits, then memset(0). */
        barrier_wait(&end_barrier);
        if (tid == 0 && !stress_failed) {
            for (uint32_t w = 0; w < BITMAP_WORDS; w++) {
                uint32_t rel = (w - w_hot) & 0x7FFFU;
                uint64_t want = (rel < 18U) ? UINT64_MAX : 0ULL;
                if (dirty_bits[w] != want) {
                    fprintf(stderr, "FAIL stress round=%d word=%u (rel=%u): got 0x%016llX want 0x%016llX\n",
                            r, w, rel, (unsigned long long)dirty_bits[w], (unsigned long long)want);
                    stress_failed = 1;
                    break;
                }
            }
            memset(dirty_bits, 0, sizeof dirty_bits);
        }
        barrier_wait(&reset_barrier);
    }
    thread_calls[tid] = calls;
}

#ifdef _WIN32
static unsigned __stdcall worker_entry(void *arg)
{
    worker_body(*(int *)arg);
    return 0;
}
#else
static void *worker_entry(void *arg)
{
    worker_body(*(int *)arg);
    return NULL;
}
#endif

static int run_mt_stress_test(void)
{
    memset(dirty_bits, 0, sizeof dirty_bits);
    barrier_init(&start_barrier, NUM_THREADS);
    barrier_init(&end_barrier, NUM_THREADS);
    barrier_init(&reset_barrier, NUM_THREADS);

    int tids[NUM_THREADS];
#ifdef _WIN32
    HANDLE threads[NUM_THREADS];
    for (int i = 0; i < NUM_THREADS; i++) {
        tids[i] = i;
        uintptr_t h = _beginthreadex(NULL, 0, worker_entry, &tids[i], 0, NULL);
        if (!h) { fprintf(stderr, "FAIL: _beginthreadex failed for thread %d\n", i); return 1; }
        threads[i] = (HANDLE)h;
    }
    WaitForMultipleObjects(NUM_THREADS, threads, TRUE, INFINITE);
    for (int i = 0; i < NUM_THREADS; i++) CloseHandle(threads[i]);
#else
    pthread_t threads[NUM_THREADS];
    for (int i = 0; i < NUM_THREADS; i++) {
        tids[i] = i;
        if (pthread_create(&threads[i], NULL, worker_entry, &tids[i]) != 0) {
            fprintf(stderr, "FAIL: pthread_create failed for thread %d\n", i);
            return 1;
        }
    }
    for (int i = 0; i < NUM_THREADS; i++) pthread_join(threads[i], NULL);
#endif

    barrier_destroy(&start_barrier);
    barrier_destroy(&end_barrier);
    barrier_destroy(&reset_barrier);

    if (stress_failed) return 1;

    uint64_t total = 0;
    for (int i = 0; i < NUM_THREADS; i++) total += thread_calls[i];
    printf("OK multi-thread: %d threads x %llu calls (%llu total) across %d stop-the-world resets, 0 lost bits\n",
           NUM_THREADS, (unsigned long long)thread_calls[0], (unsigned long long)total, NUM_ROUNDS);
    return 0;
}

int main(void)
{
    uint8_t *code = build_fake_gc_dirty();
    dirty_fn = (gc_dirty_fn)(void *)code;

    int rc = 0;
    if (run_single_thread_tests() != 0) rc = 1;
    if (rc == 0 && run_mt_stress_test() != 0) rc = 1;

    free_fake_gc_dirty(code);
    return rc;
}
EOF

case "$(uname -s)" in
    MINGW*|MSYS*|CYGWIN*) extra_libs="" ;;
    *) extra_libs="-lpthread" ;;
esac
gcc -O2 -Wall -Wextra -I"$t" -o "$t/run" "$t/run.c" $extra_libs
"$t/run"
