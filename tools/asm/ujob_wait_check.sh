#!/bin/bash
# Checks UnityJobWaitPatch (ujob_wait_for): its Original 19 bytes match UnityPlayer.dll at
# RVA 0x57970E, IAT RVA 0x184A700 resolves to KERNEL32.dll!QueryPerformanceCounter,
# ujob_wait_spin.s assembles cleanly matching UnityJobWaitPatch.cs with 8x PAUSE backoff and 8-byte aligned slots, and
# native execution tests verify spinTicks == 0 (0 QPC calls, immediate sleep), spinTicks > 0
# first-entry deadline setup + subsequent spin/expire transitions, live cell updates,
# unsigned overflow saturation, Win64 ABI stack alignment / pre-zeroed QPC buffers, and
# non-volatile register preservation (rbx, rbp, rsi, r12, xmm6..xmm15).
# Works on Windows MSYS2 UCRT64 and Linux x86-64; needs as, objcopy, objdump, nm, gcc, python3/python.
# usage: ujob_wait_check.sh [path to UnityPlayer.dll, default $SPT_PATH/UnityPlayer.dll]
set -e
here=$(cd "$(dirname "$0")" && pwd)
dll=${1:-${SPT_PATH:-/c/Games/SPT}/UnityPlayer.dll}
py=$(command -v python3 || command -v python)
t=$(mktemp -d); trap 'rm -rf "$t"' EXIT

as --64 -o "$t/spin.o" "$here/ujob_wait_spin.s"
objcopy -O binary -j .text "$t/spin.o" "$t/spin.bin"
nm "$t/spin.o" > "$t/spin.syms"
objdump -d -M intel "$t/spin.o" > "$t/spin.dis"

"$py" - "$here/../../Client/NativePatches/UnityJobWaitPatch.cs" "$dll" "$t/spin.bin" "$t/spin.syms" "$t/spin.dis" "$t/bytes.h" <<'EOF'
import re, struct, sys
cs_path, dll, bin_path, syms_path, dis_path, out_h = sys.argv[1:]

src = open(cs_path, encoding='utf-8').read()
def extract_array(name):
    m = re.search(rf'byte\[\]\s+{re.escape(name)}\s*=\s*\{{(.*?)\}}\s*;', src, re.S)
    assert m, f'missing byte[] {name} in UnityJobWaitPatch.cs'
    return bytes(int(x, 16) for x in re.findall(r'0x([0-9A-Fa-f]{2})\b', m.group(1)))

def extract_const(name):
    m = re.search(rf'const\s+(?:long|int)\s+{re.escape(name)}\s*=\s*0x([0-9A-Fa-f]+)\s*;', src)
    assert m, f'missing const {name} in UnityJobWaitPatch.cs'
    return int(m.group(1), 16)

assert extract_const('TargetRva') == 0x57970E
assert extract_const('QpcIatRva') == 0x184A700
assert extract_const('BackCmpRva') == 0x579835
assert extract_const('SleepRva') == 0x57983E
expected_original = extract_array('Original')
assert len(expected_original) == 19

d = open(dll, 'rb').read()
e = struct.unpack_from('<I', d, 0x3c)[0]
n = struct.unpack_from('<H', d, e + 6)[0]
osz = struct.unpack_from('<H', d, e + 20)[0]
opt = e + 24
dirs_off = opt + (112 if struct.unpack_from('<H', d, opt)[0] == 0x20b else 96)

sections = []
for s in range(n):
    vs, va, rs, rp = struct.unpack_from('<IIII', d, opt + osz + s * 40 + 8)
    sections.append((va, vs, rp, rs))

def rva_to_off(rva):
    for va, vs, rp, rs in sections:
        if va <= rva < va + max(vs, rs):
            return (rva - va + rp) if (rva - va) < rs else None
    return None

at = rva_to_off(0x57970E)
assert at is not None, 'RVA 0x57970E not found in PE sections'
actual_original = d[at:at + len(expected_original)]
assert actual_original == expected_original, (
    f'Original bytes at 0x57970E differ from DLL:\n'
    f'  got:  {actual_original.hex(" ")}\n'
    f'  want: {expected_original.hex(" ")}'
)

# Verify PE Import Directory maps IAT RVA 0x184A700 to KERNEL32.dll!QueryPerformanceCounter.
imp_rva, _ = struct.unpack_from('<II', d, dirs_off + 8)
imp_off = rva_to_off(imp_rva)
assert imp_off is not None, 'Import directory not found'
qpc_imp = None
idx = 0
while True:
    ilt, ts, fc, name_rva, iat = struct.unpack_from('<IIIII', d, imp_off + idx * 20)
    if ilt == 0 and name_rva == 0 and iat == 0:
        break
    n_off = rva_to_off(name_rva)
    dll_name = d[n_off:d.index(b'\x00', n_off)].decode('ascii')
    ilt_off = rva_to_off(ilt if ilt else iat)
    slot = 0
    while True:
        val = struct.unpack_from('<Q', d, ilt_off + slot * 8)[0]
        if val == 0:
            break
        if iat + slot * 8 == 0x184A700 and (val & (1 << 63)) == 0:
            h_off = rva_to_off(val & 0x7FFFFFFF)
            fn = d[h_off + 2:d.index(b'\x00', h_off + 2)].decode('ascii')
            qpc_imp = f'{dll_name}!{fn}'
        slot += 1
    idx += 1
assert qpc_imp == 'KERNEL32.dll!QueryPerformanceCounter', f'IAT 0x184A700 = {qpc_imp!r}'

syms = {}
for line in open(syms_path):
    parts = line.split()
    if len(parts) == 3:
        syms[parts[2]] = int(parts[0], 16)

end_off = syms['cave_end']
qpc_slot = syms['qpc_iat_slot']
back_slot = syms['back_cmp_slot']
sleep_slot = syms['sleep_slot']
cell_slot = syms['cell_slot']

for label, off in [('qpc_iat_slot', qpc_slot), ('back_cmp_slot', back_slot),
                   ('sleep_slot', sleep_slot), ('cell_slot', cell_slot)]:
    assert off % 8 == 0, f'{label} {off:#x} not 8-byte aligned'
assert back_slot == qpc_slot + 8, 'back_cmp_slot not contiguous after qpc_iat_slot'
assert sleep_slot == back_slot + 8, 'sleep_slot not contiguous after back_cmp_slot'
assert cell_slot == sleep_slot + 8, 'cell_slot not contiguous after sleep_slot'
assert cell_slot + 8 == end_off, 'cell_slot+8 != cave_end'

raw = open(bin_path, 'rb').read()
assert len(raw) >= end_off, 'assembled binary truncated'
assert all(b == 0x90 for b in raw[end_off:]), 'unexpected trailing COFF bytes'
routine = raw[:end_off]
assert extract_array('Routine') == routine, 'Routine in UnityJobWaitPatch.cs differs from assembled ujob_wait_spin.s'
assert extract_const('QpcIatSlot') == qpc_slot
assert extract_const('BackCmpSlot') == back_slot
assert extract_const('SleepSlot') == sleep_slot
assert extract_const('CellSlot') == cell_slot

dis = open(dis_path).read()
pause_count = sum(1 for line in dis.splitlines() if '\tpause' in line or ' pause' in line)
assert pause_count == 8, f'expected 8 pause instructions, found {pause_count}'

def fmt_cs(b):
    return ',\n'.join('    ' + ', '.join(f'0x{x:02X}' for x in b[i:i + 16]) for i in range(0, len(b), 16))

print(f'bytes: Original matches UnityPlayer.dll at 0x57970E ({len(expected_original)}), '
      f'IAT 0x184A700={qpc_imp}, routine={len(routine)} bytes, pause={pause_count}')
print(f'slots: qpc_iat_slot=0x{qpc_slot:X} (RVA 0x184A700), '
      f'back_cmp_slot=0x{back_slot:X} (RVA 0x579835), '
      f'sleep_slot=0x{sleep_slot:X} (RVA 0x57983E), '
      f'cell_slot=0x{cell_slot:X}')
print('Original (19 bytes):')
print(fmt_cs(expected_original))
print(f'Routine ({len(routine)} bytes):')
print(fmt_cs(routine))

with open(out_h, 'w') as f:
    f.write(f'#define QPC_IAT_SLOT 0x{qpc_slot:X}\n')
    f.write(f'#define BACK_CMP_SLOT 0x{back_slot:X}\n')
    f.write(f'#define SLEEP_SLOT 0x{sleep_slot:X}\n')
    f.write(f'#define CELL_SLOT 0x{cell_slot:X}\n')
    f.write('static const unsigned char routine_spin[] = {%s};\n' % ','.join(map(str, routine)))
EOF

cat > "$t/enter.S" <<'EOF'
.intel_syntax noprefix
.text
# int run_ujob_spin(void *routine, const struct CallIn *in, struct CallOut *out)
# Enters the routine with Unity's exact register/stack state at RVA 0x57970E:
#   rsp = 16-byte aligned with 32-byte Win64 shadow space at [rsp+0..0x1f]
#   rbp = rsp + 0x79 (so [rbp-0x31] == [rsp+0x48] and [rbp-0x29] == [rsp+0x50])
#   rbx, rsi, r12, xmm6..xmm15 seeded with distinct sentinels
#   r13, r14, r15, rdi loaded from *in
# Returns 1 when routine jumps to exit_back_cmp (RVA 0x579835), 2 when exit_sleep (RVA 0x57983E).
.globl run_ujob_spin, exit_back_cmp, exit_sleep
run_ujob_spin:
    push rbx
    push rbp
    push rsi
    push rdi
    push r12
    push r13
    push r14
    push r15
    sub rsp, 0x158
#ifdef _WIN32
    mov rax, rcx
    mov r10, rdx
    mov r11, r8
#else
    mov rax, rdi
    mov r10, rsi
    mov r11, rdx
#endif
    mov [rsp+0x90], r11
    mov [rsp+0x98], rsp
    lea rbp, [rsp+0x79]
    mov [rsp+0xa0], rbp
    movaps [rsp+0xb0], xmm6
    movaps [rsp+0xc0], xmm7
    movaps [rsp+0xd0], xmm8
    movaps [rsp+0xe0], xmm9
    movaps [rsp+0xf0], xmm10
    movaps [rsp+0x100], xmm11
    movaps [rsp+0x110], xmm12
    movaps [rsp+0x120], xmm13
    movaps [rsp+0x130], xmm14
    movaps [rsp+0x140], xmm15
    lea r11, [rip+xmm_sentinels]
    movaps xmm6,  [r11+0x00]
    movaps xmm7,  [r11+0x10]
    movaps xmm8,  [r11+0x20]
    movaps xmm9,  [r11+0x30]
    movaps xmm10, [r11+0x40]
    movaps xmm11, [r11+0x50]
    movaps xmm12, [r11+0x60]
    movaps xmm13, [r11+0x70]
    movaps xmm14, [r11+0x80]
    movaps xmm15, [r11+0x90]
    # Poison [rbp-0x31] ([rsp+0x48]) and [rbp-0x29] ([rsp+0x50]) so mock_qpc verifies pre-zeroing.
    mov r11, 0xdeadbeefcafebabe
    mov [rsp+0x48], r11
    mov [rsp+0x50], r11
    mov r13, [r10+0x00]
    mov r14, [r10+0x08]
    mov r15, [r10+0x10]
    mov rdi, [r10+0x18]
    mov rbx, 0x1122334455667788
    mov rsi, 0x2233445566778899
    mov r12, 0x33445566778899aa
    mov rcx, 0xbbbbbbbbbbbbbbbb
    mov rdx, 0xcccccccccccccccc
    jmp rax

exit_back_cmp:
    mov eax, 1
    jmp finish

exit_sleep:
    mov eax, 2

finish:
    mov r10, [rsp+0x90]
    mov [r10+0x00], rax
    mov [r10+0x08], rbx
    mov [r10+0x10], rbp
    mov [r10+0x18], rsi
    mov [r10+0x20], rdi
    mov [r10+0x28], r12
    mov [r10+0x30], r13
    mov [r10+0x38], r14
    mov [r10+0x40], r15
    mov r11, [rsp+0xa0]
    mov [r10+0x48], r11
    mov r11, [rsp+0x98]
    sub r11, rsp
    mov [r10+0x50], r11
    mov r11, [rsp+0x48]
    mov [r10+0x58], r11
    mov r11, [rsp+0x50]
    mov [r10+0x60], r11
    movups [r10+0x68], xmm6
    movups [r10+0x78], xmm7
    movups [r10+0x88], xmm8
    movups [r10+0x98], xmm9
    movups [r10+0xa8], xmm10
    movups [r10+0xb8], xmm11
    movups [r10+0xc8], xmm12
    movups [r10+0xd8], xmm13
    movups [r10+0xe8], xmm14
    movups [r10+0xf8], xmm15
    movaps xmm6,  [rsp+0xb0]
    movaps xmm7,  [rsp+0xc0]
    movaps xmm8,  [rsp+0xd0]
    movaps xmm9,  [rsp+0xe0]
    movaps xmm10, [rsp+0xf0]
    movaps xmm11, [rsp+0x100]
    movaps xmm12, [rsp+0x110]
    movaps xmm13, [rsp+0x120]
    movaps xmm14, [rsp+0x130]
    movaps xmm15, [rsp+0x140]
    add rsp, 0x158
    pop r15
    pop r14
    pop r13
    pop r12
    pop rdi
    pop rsi
    pop rbp
    pop rbx
    ret

.data
.balign 16
.globl xmm_sentinels
xmm_sentinels:
    .quad 0x0606060606060606, 0x6060606060606060
    .quad 0x0707070707070707, 0x7070707070707070
    .quad 0x0808080808080808, 0x8080808080808080
    .quad 0x0909090909090909, 0x9090909090909090
    .quad 0x0a0a0a0a0a0a0a0a, 0xa0a0a0a0a0a0a0a0
    .quad 0x0b0b0b0b0b0b0b0b, 0xb0b0b0b0b0b0b0b0
    .quad 0x0c0c0c0c0c0c0c0c, 0xc0c0c0c0c0c0c0c0
    .quad 0x0d0d0d0d0d0d0d0d, 0xd0d0d0d0d0d0d0d0
    .quad 0x0e0e0e0e0e0e0e0e, 0xe0e0e0e0e0e0e0e0
    .quad 0x0f0f0f0f0f0f0f0f, 0xf0f0f0f0f0f0f0f0
EOF

cat > "$t/run.c" <<'EOF'
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "bytes.h"

#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
static void *alloc_exec(size_t n)
{
    return VirtualAlloc(NULL, n, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
}
static void protect_rx(void *p, size_t n)
{
    DWORD old;
    VirtualProtect(p, n, PAGE_EXECUTE_READ, &old);
    FlushInstructionCache(GetCurrentProcess(), p, n);
}
static void free_exec(void *p, size_t n)
{
    (void)n;
    VirtualFree(p, 0, MEM_RELEASE);
}
#else
#include <sys/mman.h>
static void *alloc_exec(size_t n)
{
    return mmap(0, n, PROT_READ | PROT_WRITE | PROT_EXEC,
                MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
}
static void protect_rx(void *p, size_t n) { mprotect(p, n, PROT_READ | PROT_EXEC); }
static void free_exec(void *p, size_t n) { munmap(p, n); }
#endif

struct CallIn {
    uint64_t r13, r14, r15, rdi;
};

struct CallOut {
    uint64_t exit_kind;
    uint64_t rbx, rbp, rsi, rdi, r12, r13, r14, r15;
    uint64_t expected_rbp, rsp_delta;
    uint64_t slot_m31, slot_m29;
    uint64_t xmm[20];
};
_Static_assert(offsetof(struct CallOut, xmm) == 0x68, "CallOut.xmm at +0x68");

extern int run_ujob_spin(void *routine, const struct CallIn *in, struct CallOut *out);
extern void exit_back_cmp(void);
extern void exit_sleep(void);
extern const uint64_t xmm_sentinels[20];

static uint64_t g_cell = 0;
static int g_qpc_calls = 0;
static uint64_t g_qpc_return = 0;
static uint64_t g_qpc_observed_pre = 0;
static uintptr_t g_qpc_last_ptr = 0;
static int g_qpc_zero_cell_on_call = 0;

__attribute__((ms_abi, noinline)) static int mock_qpc(uint64_t *out)
{
    g_qpc_calls++;
    g_qpc_last_ptr = (uintptr_t)out;
    g_qpc_observed_pre = *out;
    *out = g_qpc_return;
    if (g_qpc_zero_cell_on_call)
    {
        g_cell = 0;
        g_qpc_zero_cell_on_call = 0;
    }
    // Clobber Win64 volatile registers to prove the routine reloads cell_slot after QPC.
    __asm__ volatile (
        "mov $0x5555555555555555, %%rdx\n\t"
        "mov $0x6666666666666666, %%r8\n\t"
        "mov $0x7777777777777777, %%r9\n\t"
        "mov $0x8888888888888888, %%r10\n\t"
        "mov $0x9999999999999999, %%r11\n\t"
        : : : "rdx", "r8", "r9", "r10", "r11"
    );
    return 1;
}

static void *g_qpc_iat = (void *)mock_qpc;

static int check_nonvolatile(const char *tag, const struct CallOut *o)
{
    int bad = 0;
    if (o->rbx != 0x1122334455667788ULL) { printf("FAIL [%s]: rbx clobbered (%#llx)\n", tag, (unsigned long long)o->rbx); bad = 1; }
    if (o->rbp != o->expected_rbp)       { printf("FAIL [%s]: rbp clobbered (%#llx vs %#llx)\n", tag, (unsigned long long)o->rbp, (unsigned long long)o->expected_rbp); bad = 1; }
    if (o->rsi != 0x2233445566778899ULL) { printf("FAIL [%s]: rsi clobbered (%#llx)\n", tag, (unsigned long long)o->rsi); bad = 1; }
    if (o->r12 != 0x33445566778899AAULL) { printf("FAIL [%s]: r12 clobbered (%#llx)\n", tag, (unsigned long long)o->r12); bad = 1; }
    if (o->rsp_delta != 0ULL)            { printf("FAIL [%s]: rsp delta %lld\n", tag, (long long)o->rsp_delta); bad = 1; }
    for (int i = 0; i < 20; i++)
    {
        if (o->xmm[i] != xmm_sentinels[i])
        {
            printf("FAIL [%s]: xmm%d[%d] clobbered (%#llx vs %#llx)\n",
                   tag, 6 + i / 2, i % 2, (unsigned long long)o->xmm[i], (unsigned long long)xmm_sentinels[i]);
            bad = 1;
            break;
        }
    }
    return bad;
}

#define EXPECT_EQ(tag, name, got, want) do { \
    if ((uint64_t)(got) != (uint64_t)(want)) { \
        printf("FAIL [%s]: %s got=%#llx (%llu) want=%#llx (%llu)\n", \
               tag, name, (unsigned long long)(got), (unsigned long long)(got), \
               (unsigned long long)(want), (unsigned long long)(want)); \
        failed = 1; \
    } \
} while (0)

int main(void)
{
    uint8_t *code = (uint8_t *)alloc_exec(4096);
    if (!code) { printf("FAIL: alloc_exec\n"); return 1; }
    memcpy(code, routine_spin, sizeof routine_spin);
    *(void **)(code + QPC_IAT_SLOT)  = (void *)&g_qpc_iat;
    *(void **)(code + BACK_CMP_SLOT) = (void *)exit_back_cmp;
    *(void **)(code + SLEEP_SLOT)    = (void *)exit_sleep;
    *(void **)(code + CELL_SLOT)     = (void *)&g_cell;
    protect_rx(code, 4096);

    int failed = 0;

    // 1a. spinTicks == 0, r13 == 0: skip QPC (0 calls), r14d = 0, jump to sleep_slot.
    {
        g_cell = 0;
        g_qpc_calls = 0;
        struct CallIn in = { .r13 = 0, .r14 = 11, .r15 = 1, .rdi = 0 };
        struct CallOut out = {0};
        int ret = run_ujob_spin(code, &in, &out);
        failed |= check_nonvolatile("zero_first", &out);
        EXPECT_EQ("zero_first", "exit_kind", ret, 2);
        EXPECT_EQ("zero_first", "qpc_calls", g_qpc_calls, 0);
        EXPECT_EQ("zero_first", "r14", out.r14, 0);
        EXPECT_EQ("zero_first", "r13", out.r13, 0);
        EXPECT_EQ("zero_first", "rdi", out.rdi, 0);
        EXPECT_EQ("zero_first", "r15", out.r15, 1);
    }

    // 1b. spinTicks == 0, r13 != 0 (live switch to 0 mid-wait): skip QPC, r14d = 0, sleep_slot.
    {
        g_cell = 0;
        g_qpc_calls = 0;
        struct CallIn in = { .r13 = 10000, .r14 = 12, .r15 = 1, .rdi = 10500 };
        struct CallOut out = {0};
        int ret = run_ujob_spin(code, &in, &out);
        failed |= check_nonvolatile("zero_mid", &out);
        EXPECT_EQ("zero_mid", "exit_kind", ret, 2);
        EXPECT_EQ("zero_mid", "qpc_calls", g_qpc_calls, 0);
        EXPECT_EQ("zero_mid", "r14", out.r14, 0);
    }

    // 2a. spinTicks == 500, first call (r13 == 0, QPC -> 10000):
    //     sets r13 = 10000, r15 = 10000, rdi = 10500, preserves r14d = 11, jumps to back_cmp_slot.
    {
        g_cell = 500;
        g_qpc_calls = 0;
        g_qpc_return = 10000;
        g_qpc_observed_pre = 0xFFFFFFFFFFFFFFFFULL;
        struct CallIn in = { .r13 = 0, .r14 = 11, .r15 = 1, .rdi = 0 };
        struct CallOut out = {0};
        int ret = run_ujob_spin(code, &in, &out);
        failed |= check_nonvolatile("spin500_first", &out);
        EXPECT_EQ("spin500_first", "exit_kind", ret, 1);
        EXPECT_EQ("spin500_first", "qpc_calls", g_qpc_calls, 1);
        EXPECT_EQ("spin500_first", "qpc_pre_zero", g_qpc_observed_pre, 0);
        EXPECT_EQ("spin500_first", "qpc_ptr", g_qpc_last_ptr, out.expected_rbp - 0x31);
        EXPECT_EQ("spin500_first", "r13", out.r13, 10000);
        EXPECT_EQ("spin500_first", "r15", out.r15, 10000);
        EXPECT_EQ("spin500_first", "rdi", out.rdi, 10500);
        EXPECT_EQ("spin500_first", "r14", out.r14, 11);
        if (!(out.r15 < out.rdi)) { printf("FAIL [spin500_first]: expected r15 < rdi\n"); failed = 1; }
    }

    // 2b. spinTicks == 500, second call (r13 == 10000, rdi == 10500, QPC -> 10250):
    //     sets r15 = 10250, preserves r13 = 10000 & rdi = 10500, zeroes r14d = 0, jumps to back_cmp_slot (r15 < rdi).
    {
        g_cell = 500;
        g_qpc_calls = 0;
        g_qpc_return = 10250;
        g_qpc_observed_pre = 0xFFFFFFFFFFFFFFFFULL;
        struct CallIn in = { .r13 = 10000, .r14 = 12, .r15 = 1, .rdi = 10500 };
        struct CallOut out = {0};
        int ret = run_ujob_spin(code, &in, &out);
        failed |= check_nonvolatile("spin500_mid", &out);
        EXPECT_EQ("spin500_mid", "exit_kind", ret, 1);
        EXPECT_EQ("spin500_mid", "qpc_calls", g_qpc_calls, 1);
        EXPECT_EQ("spin500_mid", "qpc_pre_zero", g_qpc_observed_pre, 0);
        EXPECT_EQ("spin500_mid", "qpc_ptr", g_qpc_last_ptr, out.expected_rbp - 0x29);
        EXPECT_EQ("spin500_mid", "r13", out.r13, 10000);
        EXPECT_EQ("spin500_mid", "rdi", out.rdi, 10500);
        EXPECT_EQ("spin500_mid", "r15", out.r15, 10250);
        EXPECT_EQ("spin500_mid", "r14", out.r14, 0);
        if (!(out.r15 < out.rdi)) { printf("FAIL [spin500_mid]: expected r15 < rdi\n"); failed = 1; }
    }

    // 2c. spinTicks == 500, third call (r13 == 10000, rdi == 10500, QPC -> 10500):
    //     sets r15 = 10500, zeroes r14d = 0, jumps to back_cmp_slot (r15 >= rdi -> sleep).
    {
        g_cell = 500;
        g_qpc_calls = 0;
        g_qpc_return = 10500;
        g_qpc_observed_pre = 0xFFFFFFFFFFFFFFFFULL;
        struct CallIn in = { .r13 = 10000, .r14 = 11, .r15 = 1, .rdi = 10500 };
        struct CallOut out = {0};
        int ret = run_ujob_spin(code, &in, &out);
        failed |= check_nonvolatile("spin500_expire_eq", &out);
        EXPECT_EQ("spin500_expire_eq", "exit_kind", ret, 1);
        EXPECT_EQ("spin500_expire_eq", "qpc_calls", g_qpc_calls, 1);
        EXPECT_EQ("spin500_expire_eq", "qpc_pre_zero", g_qpc_observed_pre, 0);
        EXPECT_EQ("spin500_expire_eq", "r13", out.r13, 10000);
        EXPECT_EQ("spin500_expire_eq", "rdi", out.rdi, 10500);
        EXPECT_EQ("spin500_expire_eq", "r15", out.r15, 10500);
        EXPECT_EQ("spin500_expire_eq", "r14", out.r14, 0);
        if (out.r15 < out.rdi) { printf("FAIL [spin500_expire_eq]: expected r15 >= rdi\n"); failed = 1; }
    }

    // 2d. spinTicks == 500, QPC > deadline (10750): r15 >= rdi -> sleep.
    {
        g_cell = 500;
        g_qpc_calls = 0;
        g_qpc_return = 10750;
        struct CallIn in = { .r13 = 10000, .r14 = 11, .r15 = 1, .rdi = 10500 };
        struct CallOut out = {0};
        int ret = run_ujob_spin(code, &in, &out);
        failed |= check_nonvolatile("spin500_expire_gt", &out);
        EXPECT_EQ("spin500_expire_gt", "exit_kind", ret, 1);
        EXPECT_EQ("spin500_expire_gt", "qpc_calls", g_qpc_calls, 1);
        EXPECT_EQ("spin500_expire_gt", "r15", out.r15, 10750);
        EXPECT_EQ("spin500_expire_gt", "r14", out.r14, 0);
        if (out.r15 < out.rdi) { printf("FAIL [spin500_expire_gt]: expected r15 >= rdi\n"); failed = 1; }
    }

    // 3. Unsigned addition overflow saturation (start near UINT64_MAX).
    {
        g_cell = 0x500;
        g_qpc_calls = 0;
        g_qpc_return = 0xFFFFFFFFFFFFFF00ULL;
        struct CallIn in = { .r13 = 0, .r14 = 11, .r15 = 1, .rdi = 0 };
        struct CallOut out = {0};
        int ret = run_ujob_spin(code, &in, &out);
        failed |= check_nonvolatile("overflow_sat", &out);
        EXPECT_EQ("overflow_sat", "exit_kind", ret, 1);
        EXPECT_EQ("overflow_sat", "r13", out.r13, 0xFFFFFFFFFFFFFF00ULL);
        EXPECT_EQ("overflow_sat", "r15", out.r15, 0xFFFFFFFFFFFFFF00ULL);
        EXPECT_EQ("overflow_sat", "rdi", out.rdi, 0xFFFFFFFFFFFFFFFFULL);
    }

    // 4. Live cell zeroed concurrently during QPC on first entry: reloads 0 -> rdi == r15 (immediate sleep).
    {
        g_cell = 500;
        g_qpc_calls = 0;
        g_qpc_return = 20000;
        g_qpc_zero_cell_on_call = 1;
        struct CallIn in = { .r13 = 0, .r14 = 11, .r15 = 1, .rdi = 0 };
        struct CallOut out = {0};
        int ret = run_ujob_spin(code, &in, &out);
        failed |= check_nonvolatile("race_zero_during_qpc", &out);
        EXPECT_EQ("race_zero_during_qpc", "exit_kind", ret, 1);
        EXPECT_EQ("race_zero_during_qpc", "qpc_calls", g_qpc_calls, 1);
        EXPECT_EQ("race_zero_during_qpc", "r13", out.r13, 20000);
        EXPECT_EQ("race_zero_during_qpc", "r15", out.r15, 20000);
        EXPECT_EQ("race_zero_during_qpc", "rdi", out.rdi, 20000);
    }

    free_exec(code, 4096);
    if (!failed) printf("OK [UjobWaitSpin]: all tests passed\n");
    return failed;
}
EOF

gcc -O1 -Wall -Wextra -I"$t" -o "$t/run" "$t/run.c" "$t/enter.S"
"$t/run"
