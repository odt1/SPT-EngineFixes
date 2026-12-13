// Stop-the-world code patching and runtime SIMD feature detection for EngineFixes.
//
// EngineFixesPatchBytesSafe rewrites live code bytes (in Mono and UnityPlayer) while all
// sibling threads in the process are suspended (converged via zero-heap NtGetNextThread
// fixpoint walks, falling back to a single pre-suspend TH32CS_SNAPTHREAD pass only when
// NtGetNextThread is unavailable) and verified not to have RIP inside the patched byte range,
// avoiding torn instruction fetches, resuming mid-instruction, or heap-lock deadlocks.
//
// Caller precondition: [target, target + len) must start and end on exact instruction
// boundaries, and no sibling thread may hold a call-stack return address inside (start, end).
//
// EngineFixesCpuFeatures queries CPUID (and XCR0 via raw XGETBV bytes) using baseline x86-64
// instructions only, so the DLL compiles without requiring -mavx2 or -mxsave.

#ifndef _WIN32
#ifndef _POSIX_C_SOURCE
#define _POSIX_C_SOURCE 200809L
#endif
#endif

#include <stddef.h>
#include <stdint.h>
#include <string.h>

#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <tlhelp32.h>
#else
#include <sys/mman.h>
#include <unistd.h>
#endif

#if defined(__x86_64__) || defined(__i386__) || defined(_M_X64) || defined(_M_IX86)
#include <cpuid.h>
#endif

#ifdef _WIN32
#define EXPORT __declspec(dllexport)
#else
#define EXPORT __attribute__((visibility("default")))
#endif

#ifdef _WIN32

#define PATCH_MAX_ATTEMPTS 32
#define PATCH_MAX_FIXPOINT 8
#define PATCH_STACK_THREADS 256
#define PATCH_INIT_THREADS 2048

typedef LONG EF_NTSTATUS;
#define EF_STATUS_NO_MORE_ENTRIES        ((EF_NTSTATUS)0x8000001AL)
#define EF_STATUS_NOT_IMPLEMENTED        ((EF_NTSTATUS)0xC0000002L)
#define EF_STATUS_INVALID_SYSTEM_SERVICE ((EF_NTSTATUS)0xC000001CL)
#define EF_STATUS_ACCESS_DENIED          ((EF_NTSTATUS)0xC0000022L)
#define EF_STATUS_NOT_SUPPORTED          ((EF_NTSTATUS)0xC00000BBL)

// Lock-free serialization flag preventing two concurrent EngineFixesPatchBytesSafe callers
// from mutually suspending each other. Acquired BEFORE suspending any sibling thread so a
// contending thread yields safely while the owner finishes and resumes all threads.
static volatile LONG g_patch_lock = 0;

static int is_nt_get_next_thread_unsupported(EF_NTSTATUS st)
{
    return st == EF_STATUS_NOT_IMPLEMENTED
        || st == EF_STATUS_INVALID_SYSTEM_SERVICE
        || st == EF_STATUS_NOT_SUPPORTED
        || st == EF_STATUS_ACCESS_DENIED;
}

typedef EF_NTSTATUS (NTAPI *PFN_NtGetNextThread)(
    HANDLE ProcessHandle,
    HANDLE ThreadHandle,
    ACCESS_MASK DesiredAccess,
    ULONG HandleAttributes,
    ULONG Flags,
    PHANDLE NewThreadHandle);

static PFN_NtGetNextThread resolve_nt_get_next_thread(void)
{
    HMODULE ntdll = GetModuleHandleW(L"ntdll.dll");
    if (ntdll == NULL)
        return NULL;

    union
    {
        FARPROC raw;
        PFN_NtGetNextThread fn;
    } cast;
    cast.raw = GetProcAddress(ntdll, "NtGetNextThread");
    return cast.fn;
}

typedef struct
{
    DWORD tid;
    HANDLE handle;
    uint8_t suspended;
} ThreadSlot;

static void close_handles(ThreadSlot *slots, size_t count)
{
    for (size_t i = 0; i < count; i++)
        CloseHandle(slots[i].handle);
}

static int has_tid(const ThreadSlot *slots, size_t count, DWORD tid)
{
    for (size_t i = 0; i < count; i++)
    {
        if (slots[i].tid == tid)
            return 1;
    }
    return 0;
}

EXPORT int EngineFixesPatchBytesSafe(void *target, const uint8_t *bytes, size_t len)
{
    if (target == NULL || bytes == NULL || len == 0)
        return 0;

    uintptr_t start = (uintptr_t)target;
    uintptr_t end = start + len;
    if (end < start)
        return 0;

    HANDLE selfProc = GetCurrentProcess();
    DWORD selfPid = GetCurrentProcessId();
    DWORD selfTid = GetCurrentThreadId();
    HANDLE heap = GetProcessHeap();
    const ACCESS_MASK threadAccess =
        THREAD_SUSPEND_RESUME | THREAD_GET_CONTEXT | THREAD_QUERY_LIMITED_INFORMATION | SYNCHRONIZE;

    while (InterlockedCompareExchange(&g_patch_lock, 1, 0) != 0)
        SwitchToThread();

    // Resolve NtGetNextThread before suspending any sibling thread (never touch loader/heap locks
    // while threads are suspended). NtGetNextThread is a direct kernel syscall walking only this
    // process's thread list with zero user-mode heap allocations.
    PFN_NtGetNextThread fnNtGetNextThread = resolve_nt_get_next_thread();

    // Pre-allocate before suspending any thread: never touch the process/CRT heap while any
    // sibling thread is suspended (a suspended thread may hold the heap lock -> deadlock).
    ThreadSlot stackSlots[PATCH_STACK_THREADS];
    ThreadSlot *slots = stackSlots;
    size_t capacity = PATCH_STACK_THREADS;
    if (heap != NULL)
    {
        ThreadSlot *initial = (ThreadSlot *)HeapAlloc(heap, 0, PATCH_INIT_THREADS * sizeof(ThreadSlot));
        if (initial != NULL)
        {
            slots = initial;
            capacity = PATCH_INIT_THREADS;
        }
    }

    int ok = 0;

    for (int attempt = 0; attempt < PATCH_MAX_ATTEMPTS; attempt++)
    {
        size_t count = 0;
        int busy = 0;
        int needGrow = 0;
        int fatal = 0;

        // Fixpoint loop: enumerate sibling threads via zero-heap NtGetNextThread, suspend newly
        // discovered siblings, synchronize via GetThreadContext + check RIP, and re-walk until a
        // fresh pass observes zero unsuspended sibling threads. If NtGetNextThread is unavailable,
        // fall back to a single pre-suspend TH32CS_SNAPTHREAD pass (never re-snapshotting while
        // any sibling thread is suspended, since Toolhelp32 allocates on the process heap).
        int maxPasses = fnNtGetNextThread != NULL ? PATCH_MAX_FIXPOINT : 1;
        for (int pass = 0; pass < maxPasses; pass++)
        {
            size_t passStart = count;
            int sawNew = 0;

            if (fnNtGetNextThread != NULL)
            {
                HANDLE cur = NULL;
                int curOwned = 0;

                for (;;)
                {
                    int isFirstCall = (cur == NULL);
                    HANDLE next = NULL;
                    EF_NTSTATUS st = fnNtGetNextThread(selfProc, cur, threadAccess, 0, 0, &next);
                    if (curOwned && cur != NULL)
                        CloseHandle(cur);
                    cur = NULL;
                    curOwned = 0;

                    if (st == EF_STATUS_NO_MORE_ENTRIES)
                        break;

                    if (st < 0 || next == NULL)
                    {
                        if (pass == 0 && isFirstCall && (next == NULL || is_nt_get_next_thread_unsupported(st)))
                        {
                            // Environment blocked or lacks NtGetNextThread on the very first call:
                            // switch to pre-suspend Toolhelp32 fallback for subsequent attempts.
                            fnNtGetNextThread = NULL;
                        }
                        busy = 1;
                        break;
                    }

                    DWORD tid = GetThreadId(next);
                    if (tid == 0)
                    {
                        // Fail closed: skip only if proven terminated; otherwise abort this pass.
                        if (WaitForSingleObject(next, 0) == WAIT_OBJECT_0)
                        {
                            cur = next;
                            curOwned = 1;
                            continue;
                        }
                        CloseHandle(next);
                        busy = 1;
                        break;
                    }

                    if (tid == selfTid || has_tid(slots, count, tid))
                    {
                        cur = next;
                        curOwned = 1;
                        continue;
                    }

                    if (count == capacity)
                    {
                        CloseHandle(next);
                        needGrow = 1;
                        busy = 1;
                        break;
                    }

                    slots[count].tid = tid;
                    slots[count].handle = next;
                    slots[count].suspended = 0;
                    count++;
                    sawNew = 1;

                    cur = next;
                    curOwned = 0;
                }

                if (curOwned && cur != NULL)
                    CloseHandle(cur);

                if (busy)
                    break;
            }
            else
            {
                // Pre-suspend fallback only (pass == 0, zero threads suspended).
                HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
                if (snap == INVALID_HANDLE_VALUE)
                {
                    if (GetLastError() == ERROR_BAD_LENGTH)
                        busy = 1;
                    else
                        fatal = 1;
                    break;
                }

                THREADENTRY32 te;
                te.dwSize = sizeof(te);
                if (!Thread32First(snap, &te))
                {
                    CloseHandle(snap);
                    fatal = 1;
                    break;
                }

                do
                {
                    if (te.dwSize >= offsetof(THREADENTRY32, th32OwnerProcessID) + sizeof(te.th32OwnerProcessID)
                        && te.th32OwnerProcessID == selfPid
                        && te.th32ThreadID != selfTid)
                    {
                        if (has_tid(slots, count, te.th32ThreadID))
                        {
                            te.dwSize = sizeof(te);
                            continue;
                        }

                        if (count == capacity)
                        {
                            needGrow = 1;
                            busy = 1;
                            break;
                        }

                        HANDLE h = OpenThread(threadAccess, FALSE, te.th32ThreadID);
                        if (h == NULL)
                        {
                            if (GetLastError() != ERROR_INVALID_PARAMETER)
                            {
                                busy = 1;
                                break;
                            }

                            // Thread naturally exited between snapshot and OpenThread.
                            te.dwSize = sizeof(te);
                            continue;
                        }

                        slots[count].tid = te.th32ThreadID;
                        slots[count].handle = h;
                        slots[count].suspended = 0;
                        count++;
                        sawNew = 1;
                    }

                    te.dwSize = sizeof(te);
                } while (Thread32Next(snap, &te));

                CloseHandle(snap);

                if (busy)
                    break;
            }

            if (!sawNew)
                break;

            for (size_t i = passStart; i < count; i++)
            {
                if (SuspendThread(slots[i].handle) != (DWORD)-1)
                {
                    slots[i].suspended = 1;
                }
                else
                {
                    // Direct zero-heap NtWaitForSingleObject check (avoids STILL_ACTIVE == 259 ambiguity).
                    if (WaitForSingleObject(slots[i].handle, 0) != WAIT_OBJECT_0)
                    {
                        busy = 1;
                        break;
                    }
                }
            }

            if (busy)
                break;

            for (size_t i = passStart; i < count; i++)
            {
                if (!slots[i].suspended)
                    continue;

                _Alignas(16) CONTEXT ctx;
                memset(&ctx, 0, sizeof(ctx));
                ctx.ContextFlags = CONTEXT_CONTROL;
                if (!GetThreadContext(slots[i].handle, &ctx))
                {
                    busy = 1;
                    break;
                }

                uintptr_t rip = (uintptr_t)ctx.Rip;
                if (rip >= start && rip < end)
                {
                    busy = 1;
                    break;
                }
            }

            if (busy)
                break;

            if (fnNtGetNextThread != NULL && pass + 1 == maxPasses)
            {
                busy = 1;
                break;
            }
        }

        if (!fatal && !busy)
        {
            DWORD oldProtect = 0;
            if (VirtualProtect(target, len, PAGE_EXECUTE_READWRITE, &oldProtect))
            {
                memcpy(target, bytes, len);
                DWORD dummy = 0;
                VirtualProtect(target, len, oldProtect, &dummy);
                FlushInstructionCache(selfProc, target, len);
                ok = 1;
            }
        }

        for (size_t i = 0; i < count; i++)
        {
            if (slots[i].suspended)
                ResumeThread(slots[i].handle);
        }
        close_handles(slots, count);

        if (fatal || !busy)
            break;

        if (needGrow && attempt + 1 < PATCH_MAX_ATTEMPTS)
        {
            size_t newCap = capacity * 2;
            if (heap == NULL || newCap < capacity || newCap > SIZE_MAX / sizeof(ThreadSlot))
                break;

            ThreadSlot *grown = (slots == stackSlots)
                ? (ThreadSlot *)HeapAlloc(heap, 0, newCap * sizeof(ThreadSlot))
                : (ThreadSlot *)HeapReAlloc(heap, 0, slots, newCap * sizeof(ThreadSlot));
            if (grown == NULL)
                break;

            slots = grown;
            capacity = newCap;
        }
        else if (attempt + 1 < PATCH_MAX_ATTEMPTS)
        {
            SwitchToThread();
        }
    }

    if (slots != stackSlots)
        HeapFree(heap, 0, slots);

    InterlockedExchange(&g_patch_lock, 0);
    return ok;
}

#else

EXPORT int EngineFixesPatchBytesSafe(void *target, const uint8_t *bytes, size_t len)
{
    if (target == NULL || bytes == NULL || len == 0)
        return 0;

    uintptr_t start = (uintptr_t)target;
    uintptr_t end = start + len;
    if (end < start)
        return 0;

    long pageSize = sysconf(_SC_PAGESIZE);
    if (pageSize <= 0)
        return 0;

    uintptr_t pageMask = (uintptr_t)pageSize - 1u;
    uintptr_t pageStart = start & ~pageMask;
    uintptr_t span = end - pageStart;
    if (span > UINTPTR_MAX - pageMask)
        return 0;
    size_t protLen = (size_t)((span + pageMask) & ~pageMask);

    if (mprotect((void *)pageStart, protLen, PROT_READ | PROT_WRITE | PROT_EXEC) != 0)
        return 0;

    memcpy(target, bytes, len);
    __builtin___clear_cache((char *)target, (char *)target + len);
    int restored = mprotect((void *)pageStart, protLen, PROT_READ | PROT_EXEC);
    (void)restored;
    return 1;
}

#endif

#define ENGINEFIXES_CPU_AVX2          (1u << 0)
#define ENGINEFIXES_CPU_SSE41         (1u << 1)
#define ENGINEFIXES_CPU_POPCNT        (1u << 2)
#define ENGINEFIXES_CPU_INVARIANT_TSC (1u << 3)

#if defined(__x86_64__) || defined(__i386__) || defined(_M_X64) || defined(_M_IX86)

static uint64_t read_xcr0(void)
{
    uint32_t lo, hi;
    __asm__ __volatile__(
        ".byte 0x0f, 0x01, 0xd0"
        : "=a"(lo), "=d"(hi)
        : "c"(0u)
    );
    return ((uint64_t)hi << 32) | (uint64_t)lo;
}

EXPORT uint32_t EngineFixesCpuFeatures(void)
{
    unsigned int eax = 0, ebx = 0, ecx = 0, edx = 0;
    __cpuid(0, eax, ebx, ecx, edx);
    unsigned int maxLeaf = eax;
    if (maxLeaf < 1u)
        return 0;

    __cpuid(1, eax, ebx, ecx, edx);
    unsigned int ecx1 = ecx;

    uint32_t features = 0;
    if ((ecx1 & (1u << 19)) != 0)
        features |= ENGINEFIXES_CPU_SSE41;
    if ((ecx1 & (1u << 23)) != 0)
        features |= ENGINEFIXES_CPU_POPCNT;

    // AVX2 is safe only when OSXSAVE (leaf 1 ECX bit 27), AVX (leaf 1 ECX bit 28),
    // XCR0 XMM+YMM state (bits 1..2), max basic leaf >= 7, and leaf 7.0 EBX bit 5 are all set.
    const unsigned int avxMask = (1u << 27) | (1u << 28);
    if (maxLeaf >= 7u && (ecx1 & avxMask) == avxMask)
    {
        if ((read_xcr0() & 0x6u) == 0x6u)
        {
            __cpuid_count(7, 0, eax, ebx, ecx, edx);
            if ((ebx & (1u << 5)) != 0)
                features |= ENGINEFIXES_CPU_AVX2;
        }
    }

    unsigned int extMax = 0, extB = 0, extC = 0, extD = 0;
    __cpuid(0x80000000u, extMax, extB, extC, extD);
    if (extMax >= 0x80000007u)
    {
        __cpuid(0x80000007u, eax, ebx, ecx, edx);
        if ((edx & (1u << 8)) != 0)
            features |= ENGINEFIXES_CPU_INVARIANT_TSC;
    }

    return features;
}

static uint64_t read_tsc_serialized(void)
{
    uint32_t lo, hi;
    __asm__ __volatile__(
        "lfence\n\t"
        "rdtsc"
        : "=a"(lo), "=d"(hi)
        :
        : "memory"
    );
    return ((uint64_t)hi << 32) | (uint64_t)lo;
}

#ifdef _WIN32
static volatile LONG64 g_cached_tsc_per_us = 0;

static int read_qpc_bracketed(LARGE_INTEGER *qpcOut, uint64_t *tscMidOut)
{
    uint64_t tPre = read_tsc_serialized();
    if (!QueryPerformanceCounter(qpcOut))
        return 0;
    uint64_t tPost = read_tsc_serialized();
    if (tPost < tPre || (tPost - tPre) > 100000ULL)
        return 0;
    *tscMidOut = tPre + ((tPost - tPre) >> 1);
    return 1;
}

EXPORT uint64_t EngineFixesCalibrateTscPerUs(void)
{
    LONG64 cached = InterlockedCompareExchange64(&g_cached_tsc_per_us, 0, 0);
    if (cached > 0)
        return (uint64_t)cached;

    if ((EngineFixesCpuFeatures() & ENGINEFIXES_CPU_INVARIANT_TSC) == 0)
        return 0;

    LARGE_INTEGER freq;
    if (!QueryPerformanceFrequency(&freq) || freq.QuadPart <= 0)
        return 0;

    // Collect 3 clean bracketed 2 ms samples (up to 9 attempts), rejecting preempted
    // endpoints (> 100k cycles per QPC call) or > 5 ms windows, and cache their median.
    // Fails closed (returns 0 without caching) if 3 clean samples cannot be collected.
    LONG64 targetTicks = freq.QuadPart / 500;
    if (targetTicks < 1)
        targetTicks = 1;
    LONG64 maxWindowTicks = freq.QuadPart / 200;
    if (maxWindowTicks < targetTicks * 2)
        maxWindowTicks = targetTicks * 2;

    uint64_t samples[3];
    int good = 0;

    for (int attempt = 0; attempt < 9 && good < 3; attempt++)
    {
        LARGE_INTEGER q0, q1;
        uint64_t t0 = 0, t1 = 0;
        if (!read_qpc_bracketed(&q0, &t0))
            continue;

        for (;;)
        {
            __asm__ __volatile__("pause" ::: "memory");
            if (!QueryPerformanceCounter(&q1))
                return 0;
            if (q1.QuadPart - q0.QuadPart >= targetTicks)
                break;
        }

        if (!read_qpc_bracketed(&q1, &t1))
            continue;

        LONG64 dq = q1.QuadPart - q0.QuadPart;
        if (dq <= 0 || dq > maxWindowTicks || t1 <= t0)
            continue;

        uint64_t dt = t1 - t0;
        double us = ((double)dq * 1000000.0) / (double)freq.QuadPart;
        if (us <= 0.0)
            continue;

        double rate = (double)dt / us;
        if (rate < 100.0 || rate > 20000.0)
            continue;

        samples[good++] = (uint64_t)(rate + 0.5);
    }

    if (good < 3)
        return 0;

    // Median of 3 samples
    uint64_t a = samples[0], b = samples[1], c = samples[2];
    if (a > b) { uint64_t tmp = a; a = b; b = tmp; }
    if (b > c) { uint64_t tmp = b; b = c; c = tmp; }
    if (a > b) { uint64_t tmp = a; a = b; b = tmp; }
    uint64_t median = b;

    InterlockedExchange64(&g_cached_tsc_per_us, (LONG64)median);
    return median;
}
#else
EXPORT uint64_t EngineFixesCalibrateTscPerUs(void)
{
    return 0;
}
#endif

#else

EXPORT uint32_t EngineFixesCpuFeatures(void)
{
    return 0;
}

EXPORT uint64_t EngineFixesCalibrateTscPerUs(void)
{
    return 0;
}

#endif
