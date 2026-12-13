.intel_syntax noprefix
.text
# Wave A7: Two-layer optimization for mono-2.0-bdwgc.dll concurrent hashtable lookups
# (Unity 2022.3.43f1 MonoBleedingEdge, RSDS 84118EDF9E7A43D6B39AAD583715AA2F1).
#
# Layer 1: Mono.ConcHashtableLookup (mono_conc_hashtable_lookup @ RVA 0x8AAF0..0x8AB0C, 29B entry
#   -> unrestricted 64-bit cave via indirect 64-bit jmp [rip + slot]).
#   - Patching ONLY the 29 bytes [0x8AAF0, 0x8AB0D) before the first `call [r14+0x8]` at 0x8AB0D
#     guarantees ZERO sibling-thread return addresses exist inside the patched span during live
#     stop-the-world apply/restore (0x8AB11 / 0x8AB2B / 0x8ABDF remain 100% untouched stock code).
#   - Fast path (equal_func == NULL && hash_func == mono_aligned_addr_hash 0x195F10 && tls_idx >= 0
#     && hazard_table != NULL): pure-leaf x86-64 TSO lookup that inlines mono_aligned_addr_hash +
#     mix_hash + mono_hazard_pointer_get, drops 5 redundant LoadLoad/LoadStore `lock or [rsp], 0`
#     fences while STRICTLY KEEPING StoreLoad Fence #1 (`lock or dword ptr [rsp + 0x10], 0`) between
#     `hp[0] = table` and `ht->table == table`.
#   - Slow path (any other hash/equal func, tls_idx < 0, or NULL tls/hazard_table): executes the
#     exact original 29 bytes (full .pdata prologue + register setup) and jumps back to RVA 0x8AB0D.
#   - Uses 64-bit absolute literal slots so AllocateCave works at any 64-bit VA (zero low-4GB ASLR
#     contention on FIKA Headless / Wine).
#
# Layer 2: Mono.RuntimeInvokeCache (mono_jit_runtime_invoke @ RVA 0x2943B9..0x2943BD, 5B `call`
#   -> near cave with 32 KB RW direct-mapped cache + 16B RW control header).
#   - Direct-mapped 2048 x 16B = 32 KB L1D/L2 cache gated strictly on:
#       rbx == ctrl->main_tls  (MainThread only; zero races, zero atomics; 0 when disabled)
#       rcx == ctrl->root_ht   (Unity Root Domain runtime_invoke_hash only)
#       (method+0x20 & 0x200) == 0  (never caches dynamic methods, the sole removable entries)
#   - On cache miss: calls slot_lookup (mono_conc_hashtable_lookup @ RVA 0x8AAF0); populates cache
#     only when return value != NULL.
#   - On non-MainThread / non-root / dynamic method: tail-jumps straight to slot_lookup.
#
# Helper: read_mono_tls(uint32_t *tls_index_ptr /*rcx*/) -> void *tls_block
#   - Reads gs:[0x58][*tls_index_ptr] once on MainThread during Init/Apply so Managed code captures
#     the exact main_tls pointer matching `rbx` at mono_jit_runtime_invoke+0x5A (0x29433A).

.globl conc_ht_entry, conc_ht_entry_cave_slot, conc_ht_entry_end
.globl conc_ht_cave
.globl conc_ht_slot_aligned_hash, conc_ht_slot_tls_index_ptr
.globl conc_ht_slot_hazard_table_ptr, conc_ht_slot_slow_resume
.globl conc_ht_cave_end
.globl ri_cache_cave, ri_cache_slot_data, ri_cache_slot_lookup, ri_cache_cave_end
.globl read_mono_tls, read_mono_tls_end

# 1. In-place 29B entry trampoline at mono_conc_hashtable_lookup (RVA 0x8AAF0..0x8AB0C)
conc_ht_entry:
    jmp  qword ptr [rip + conc_ht_entry_cave_slot]
    .balign 8, 0x90
conc_ht_entry_cave_slot:
    .quad 0
    .fill 29 - (. - conc_ht_entry), 1, 0x90
conc_ht_entry_end:

# 2. Layer 1 cave: TSO fast path + exact 29B slow fallback to RVA 0x8AB0D
.balign 16, 0x90
conc_ht_cave:
    # Fast-path guard: equal_func == NULL && hash_func == mono_aligned_addr_hash (0x195F10)
    cmp  qword ptr [rcx + 0x10], 0
    jne  .Lconc_slow
    mov  rax, qword ptr [rip + conc_ht_slot_aligned_hash]
    cmp  qword ptr [rcx + 0x08], rax
    jne  .Lconc_slow

    # Inline mono_hazard_pointer_get (0x7A210):
    #   tls = gs:[0x58][*_tls_index]; idx = *(int32_t*)(tls + 0x24); hp = &hazard_table[idx]
    mov  r8,  qword ptr [rip + conc_ht_slot_tls_index_ptr]
    mov  eax, dword ptr [r8]
    mov  r9,  qword ptr gs:[0x58]
    mov  r9,  qword ptr [r9 + rax*8]
    test r9,  r9
    jz   .Lconc_slow
    movsxd r10, dword ptr [r9 + 0x24]
    test r10d, r10d
    js   .Lconc_slow
    mov  r11, qword ptr [rip + conc_ht_slot_hazard_table_ptr]
    mov  r11, qword ptr [r11]
    test r11, r11
    jz   .Lconc_slow
    lea  r10, [r10 + r10*2]
    lea  r11, [r11 + r10*8]                  # r11 = &hazard_table[idx] (hp)

    # Inline mono_aligned_addr_hash (0x195F10) + mix_hash (0x8AB11..0x8AB20)
    mov  eax, edx
    shr  eax, 3
    imul eax, eax, 0x9E3779B1
    imul r8d, eax, 0x349C9
    imul eax, eax, 0x1BD200
    sar  r8d, 16
    xor  r8d, eax                            # r8d = mixed 32-bit hash
    mov  dword ptr [rsp + 0x08], r8d         # spill in Win64 caller home space (same slot as stock 0x8AB22)

.Lconc_acquire:
    mov  rax, qword ptr [rcx]                # table = ht->table
    mov  qword ptr [r11], rax                # hp[0] = table (Store)
    lock or dword ptr [rsp + 0x10], 0        # REQUIRED StoreLoad Fence #1 (hazard-pointer Dekker barrier; home-space slot avoids STLF stall on [rsp])
    cmp  rax, qword ptr [rcx]                # table == ht->table? (Load)
    jne  .Lconc_acquire                      # concurrent rehash: overwrite hp[0] and retry

    mov  r9d, dword ptr [rax]                # table->table_size (power of 2)
    dec  r9d                                 # mask = table_size - 1 (zero-extends to r9)
    shl  r9,  4                              # byte_mask = (table_size - 1) << 4
    mov  r10d, r8d                           # zero-extend 32-bit hash
    shl  r10, 4
    and  r10, r9                             # byte_off = (hash & mask) << 4
    mov  rax, qword ptr [rax + 0x08]         # rax = table->kvs

.Lconc_probe:
    mov  r8,  qword ptr [rax + r10]          # single atomic load of kvs[i].key
    test r8,  r8
    jz   .Lconc_empty
    cmp  r8,  rdx
    je   .Lconc_found
    add  r10, 16
    and  r10, r9
    jmp  .Lconc_probe

.Lconc_found:
    # x86-64 TSO guarantees Load(key) -> Load(value) and Load(value) -> Store(hp[0] = 0)
    mov  rax, qword ptr [rax + r10 + 8]      # kvs[i].value
    mov  qword ptr [r11], 0                  # hp[0] = 0
    ret

.Lconc_empty:
    # x86-64 TSO guarantees Load(key == 0) -> Load(ht->table) and Load(ht->table) -> Store(hp[0] = 0)
    mov  rax, qword ptr [r11]                # table (saved in thread-private hp[0])
    cmp  rax, qword ptr [rcx]                # table == ht->table?
    jne  .Lconc_retry                        # table rehashed concurrently -> retry
    xor  eax, eax                            # not found -> return NULL
    mov  qword ptr [r11], 0                  # hp[0] = 0
    ret

.Lconc_retry:
    mov  r8d, dword ptr [rsp + 0x08]         # reload mixed hash
    jmp  .Lconc_acquire

.Lconc_slow:
    # Exact original 29 bytes of mono_conc_hashtable_lookup (0x8AAF0..0x8AB0C)
    mov  qword ptr [rsp + 0x10], rbx
    push rbp
    push rsi
    push rdi
    push r12
    push r13
    push r14
    push r15
    sub  rsp, 0x20
    mov  r14, rcx
    mov  r13, rdx
    mov  rcx, rdx
    jmp  qword ptr [rip + conc_ht_slot_slow_resume]

.balign 8, 0x90
conc_ht_slot_aligned_hash:
    .quad 0
conc_ht_slot_tls_index_ptr:
    .quad 0
conc_ht_slot_hazard_table_ptr:
    .quad 0
conc_ht_slot_slow_resume:
    .quad 0
conc_ht_cave_end:

# 3. Layer 2 near cave: MainThread 32 KB direct-mapped cache called from mono_jit_runtime_invoke (0x2943B9)
#    RW data block at [rip + ri_cache_slot_data]:
#      +0x0000 .. +0x7FFF : 2048 x 16B { MonoMethod* key; RuntimeInvokeInfo* val; }
#      +0x8000            : volatile uint64_t main_tls (0 when disabled)
#      +0x8008            : volatile uint64_t root_ht  (root_domain->runtime_info->runtime_invoke_hash)
.balign 16, 0x90
ri_cache_cave:
    mov  r10, qword ptr [rip + ri_cache_slot_data]
    cmp  rbx, qword ptr [r10 + 0x8000]       # MainThread only
    jne  .Lri_tail
    cmp  rcx, qword ptr [r10 + 0x8008]       # Unity Root Domain runtime_invoke_hash only
    jne  .Lri_tail
    test word ptr [rdx + 0x20], 0x200        # method->dynamic? (only removable entries -> never cache)
    jnz  .Lri_tail
    mov  eax, edx
    shr  eax, 4
    imul eax, eax, 0x9E3779B1                # Fibonacci hash on 16B-aligned MonoMethod*
    shr  eax, 21                             # 0..2047
    shl  eax, 4                              # 0..32752 (zero-extends to rax)
    cmp  qword ptr [r10 + rax], rdx          # cache[slot].key == method?
    jne  .Lri_miss
    mov  rax, qword ptr [r10 + rax + 8]      # cache[slot].val (RuntimeInvokeInfo*)
    ret

.Lri_tail:
    jmp  qword ptr [rip + ri_cache_slot_lookup]

.Lri_miss:
    sub  rsp, 0x38                           # 16B-aligned stack + 32B shadow + 16B private locals
    mov  qword ptr [rsp + 0x20], rdx         # save method
    mov  qword ptr [rsp + 0x28], rax         # save slot_off
    call qword ptr [rip + ri_cache_slot_lookup]
    test rax, rax
    jz   .Lri_miss_done                      # never cache NULL (method not yet compiled)
    mov  r10, qword ptr [rip + ri_cache_slot_data]
    mov  rcx, qword ptr [rsp + 0x20]
    mov  rdx, qword ptr [rsp + 0x28]
    mov  qword ptr [r10 + rdx], rcx
    mov  qword ptr [r10 + rdx + 8], rax
.Lri_miss_done:
    add  rsp, 0x38
    ret

.balign 8, 0x90
ri_cache_slot_data:
    .quad 0
ri_cache_slot_lookup:
    .quad 0
ri_cache_cave_end:

# 4. Tiny helper: read_mono_tls(uint32_t *tls_index_ptr /*rcx*/) -> void *tls_block
.balign 16, 0x90
read_mono_tls:
    mov  eax, dword ptr [rcx]
    mov  rcx, qword ptr gs:[0x58]
    mov  rax, qword ptr [rcx + rax*8]
    ret
read_mono_tls_end:
