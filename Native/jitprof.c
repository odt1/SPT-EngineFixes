// Pure C11 Mono JIT profiler bridge for EngineFixes (MSYS2 UCRT64, zero C++ CRT).
//
// Observes Mono JIT method completions via mono-2.0-bdwgc.dll's profiler API, filters out
// tokenless wrappers and dynamic-image methods lock-free inside the callback, deduplicates
// by MonoMethod* pointer with main-thread+raid tier promotion, and hands records to managed
// code in bounded batches via EngineFixesJitDrain.
//
// Verified against EFT 0.16.9.40743 mono-2.0-bdwgc.dll (84118EDF9E7A43D6B39AAD583715AA2F1):
// - mono_profiler_set_{jit_done,method_free}_callback CAS-swaps the callback pointer and
//   atomically updates mono_profiler_state.*_count, so setting NULL cleanly detaches with
//   0.00% runtime overhead while EngineFixesNative.dll stays mapped until OS exit.
// - mono_method_get_token, mono_method_get_class, mono_class_get_type, mono_class_get_image,
//   and mono_image_is_dynamic are 1-2 instruction lock-free field reads.

#include <stddef.h>
#include <stdint.h>
#include <string.h>

#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#define EXPORT __declspec(dllexport)
#else
#define EXPORT __attribute__((visibility("default")))
#endif

#define EF_JIT_FLAG_MAIN_THREAD  (1u << 0)
#define EF_JIT_FLAG_IN_RAID      (1u << 1)
#define EF_JIT_TIER0_MASK        (EF_JIT_FLAG_MAIN_THREAD | EF_JIT_FLAG_IN_RAID)

#define EF_JIT_PHASE_MENU        0
#define EF_JIT_PHASE_RAID        1

#define EF_JIT_INIT_SEEN_CAP     (1u << 17) /* 131,072 buckets (holds ~91k before first rehash) */
#define EF_JIT_MAX_SEEN_CAP      (1u << 21) /* 2,097,152 buckets safety ceiling */
#define EF_JIT_INIT_PENDING_CAP  (1u << 16) /* 65,536 records */
#define EF_JIT_MAX_PENDING_CAP   (1u << 20) /* 1,048,576 records safety ceiling */

typedef struct
{
    void *method;
    uint32_t flags;
    uint32_t reserved;
} EfJitRecord;

_Static_assert(sizeof(EfJitRecord) == 16, "EfJitRecord ABI size must be 16 bytes");

typedef struct
{
    uintptr_t key; /* 0 = empty, 1 = tombstone, else MonoMethod* */
    uint8_t flags;
    uint8_t pad[7];
} EfSeenSlot;

typedef struct
{
    EfSeenSlot *seen;
    size_t seen_cap;        /* power of 2 */
    size_t seen_live;
    size_t seen_tombstones;

    EfJitRecord *pending;
    size_t pending_cap;
    size_t pending_head;
    size_t pending_tail;

    uint64_t dropped;
} EfJitQueue;

static inline size_t hash_ptr(uintptr_t p)
{
    uint64_t x = (uint64_t)p;
    x = (x ^ (x >> 30)) * 0xbf58476d1ce4e5b9ULL;
    x = (x ^ (x >> 27)) * 0x94d049bb133111ebULL;
    return (size_t)(x ^ (x >> 31));
}

#ifdef _WIN32

static void *ef_alloc_zero(size_t bytes)
{
    HANDLE heap = GetProcessHeap();
    if (heap == NULL || bytes == 0)
        return NULL;
    return HeapAlloc(heap, HEAP_ZERO_MEMORY, bytes);
}

static void ef_free(void *ptr)
{
    if (ptr == NULL)
        return;
    HANDLE heap = GetProcessHeap();
    if (heap != NULL)
        HeapFree(heap, 0, ptr);
}

static int queue_init(EfJitQueue *q, size_t seen_cap, size_t pending_cap)
{
    memset(q, 0, sizeof(*q));
    q->seen = (EfSeenSlot *)ef_alloc_zero(seen_cap * sizeof(EfSeenSlot));
    if (q->seen == NULL)
        return 0;
    q->pending = (EfJitRecord *)ef_alloc_zero(pending_cap * sizeof(EfJitRecord));
    if (q->pending == NULL)
    {
        ef_free(q->seen);
        q->seen = NULL;
        return 0;
    }
    q->seen_cap = seen_cap;
    q->pending_cap = pending_cap;
    return 1;
}

static void queue_destroy(EfJitQueue *q)
{
    ef_free(q->seen);
    ef_free(q->pending);
    memset(q, 0, sizeof(*q));
}

static int queue_rehash(EfJitQueue *q, size_t new_cap)
{
    if (new_cap > EF_JIT_MAX_SEEN_CAP)
        return 0;

    EfSeenSlot *next = (EfSeenSlot *)ef_alloc_zero(new_cap * sizeof(EfSeenSlot));
    if (next == NULL)
        return 0;

    size_t mask = new_cap - 1;
    size_t live = 0;
    for (size_t i = 0; i < q->seen_cap; i++)
    {
        uintptr_t k = q->seen[i].key;
        if (k <= 1u)
            continue;
        size_t idx = hash_ptr(k) & mask;
        while (next[idx].key != 0)
            idx = (idx + 1) & mask;
        next[idx].key = k;
        next[idx].flags = q->seen[i].flags;
        live++;
    }

    ef_free(q->seen);
    q->seen = next;
    q->seen_cap = new_cap;
    q->seen_live = live;
    q->seen_tombstones = 0;
    return 1;
}

static int queue_push_pending(EfJitQueue *q, void *method, uint32_t flags)
{
    if (q->pending_tail == q->pending_cap)
    {
        if (q->pending_head > 0)
        {
            size_t count = q->pending_tail - q->pending_head;
            if (count > 0)
                memmove(q->pending, q->pending + q->pending_head, count * sizeof(EfJitRecord));
            q->pending_head = 0;
            q->pending_tail = count;
        }
    }

    if (q->pending_tail == q->pending_cap)
    {
        if (q->pending_cap >= EF_JIT_MAX_PENDING_CAP)
        {
            q->dropped++;
            return 0;
        }
        size_t new_cap = q->pending_cap * 2;
        if (new_cap > EF_JIT_MAX_PENDING_CAP)
            new_cap = EF_JIT_MAX_PENDING_CAP;
        EfJitRecord *grown = (EfJitRecord *)ef_alloc_zero(new_cap * sizeof(EfJitRecord));
        if (grown == NULL)
        {
            q->dropped++;
            return 0;
        }
        memcpy(grown, q->pending, q->pending_tail * sizeof(EfJitRecord));
        ef_free(q->pending);
        q->pending = grown;
        q->pending_cap = new_cap;
    }

    EfJitRecord *slot = &q->pending[q->pending_tail++];
    slot->method = method;
    slot->flags = flags;
    slot->reserved = 0;
    return 1;
}

static void queue_record(EfJitQueue *q, void *method, uint32_t flags)
{
    uintptr_t key = (uintptr_t)method;
    if (key <= 1u || q->seen == NULL)
        return;

    /* Maintain load factor <= 0.70 (live + tombstones). */
    if ((q->seen_live + q->seen_tombstones + 1) * 10 >= q->seen_cap * 7)
    {
        size_t target_cap = (q->seen_live * 10 >= q->seen_cap * 5) ? (q->seen_cap * 2) : q->seen_cap;
        if (!queue_rehash(q, target_cap))
        {
            /* If at max cap, still allow in-place updates; reject new inserts only if table is near-full. */
            if (q->seen_live + q->seen_tombstones + 1 >= q->seen_cap)
            {
                q->dropped++;
                return;
            }
        }
    }

    size_t mask = q->seen_cap - 1;
    size_t idx = hash_ptr(key) & mask;
    size_t first_tomb = (size_t)-1;

    for (size_t probe = 0; probe < q->seen_cap; probe++)
    {
        uintptr_t cur = q->seen[idx].key;
        if (cur == key)
        {
            /* Already seen: re-enqueue only when THIS compile event is tier 0 (main thread + raid)
               and we had not previously recorded tier 0 for this method. */
            uint8_t prev = q->seen[idx].flags;
            if ((prev & EF_JIT_TIER0_MASK) != EF_JIT_TIER0_MASK
                && (flags & EF_JIT_TIER0_MASK) == EF_JIT_TIER0_MASK)
            {
                q->seen[idx].flags = (uint8_t)flags;
                queue_push_pending(q, method, flags);
            }
            return;
        }
        if (cur == 0)
        {
            size_t dst = (first_tomb != (size_t)-1) ? first_tomb : idx;
            if (first_tomb != (size_t)-1)
                q->seen_tombstones--;
            q->seen[dst].key = key;
            q->seen[dst].flags = (uint8_t)flags;
            q->seen_live++;
            queue_push_pending(q, method, flags);
            return;
        }
        if (cur == 1u && first_tomb == (size_t)-1)
            first_tomb = idx;

        idx = (idx + 1) & mask;
    }

    q->dropped++;
}

static void queue_scrub_freed(EfJitQueue *q, void *method)
{
    uintptr_t key = (uintptr_t)method;
    if (key <= 1u || q->seen == NULL)
        return;

    size_t mask = q->seen_cap - 1;
    size_t idx = hash_ptr(key) & mask;
    int found = 0;

    for (size_t probe = 0; probe < q->seen_cap; probe++)
    {
        uintptr_t cur = q->seen[idx].key;
        if (cur == 0)
            break;
        if (cur == key)
        {
            q->seen[idx].key = 1u; /* tombstone */
            q->seen[idx].flags = 0;
            q->seen_live--;
            q->seen_tombstones++;
            found = 1;
            break;
        }
        idx = (idx + 1) & mask;
    }

    if (!found)
        return;

    for (size_t i = q->pending_head; i < q->pending_tail; i++)
    {
        if (q->pending[i].method == method)
            q->pending[i].method = NULL;
    }
}

static int queue_drain(EfJitQueue *q, EfJitRecord *out_buf, int capacity)
{
    if (out_buf == NULL || capacity <= 0 || q->pending == NULL)
        return 0;

    int written = 0;
    while (written < capacity && q->pending_head < q->pending_tail)
    {
        EfJitRecord rec = q->pending[q->pending_head++];
        if (rec.method != NULL)
            out_buf[written++] = rec;
    }

    if (q->pending_head == q->pending_tail)
    {
        q->pending_head = 0;
        q->pending_tail = 0;
    }
    return written;
}

static void queue_discard_pending(EfJitQueue *q)
{
    q->pending_head = 0;
    q->pending_tail = 0;
}

/* -------------------------------------------------------------------------
 * Mono profiler types & globals
 * ------------------------------------------------------------------------- */

typedef void (*PFN_MonoJitDoneCb)(void *prof, void *method, void *jinfo);
typedef void (*PFN_MonoMethodFreeCb)(void *prof, void *method);

typedef void *(*PFN_mono_profiler_create)(void *prof);
typedef void (*PFN_mono_profiler_set_jit_done_callback)(void *handle, PFN_MonoJitDoneCb cb);
typedef void (*PFN_mono_profiler_set_method_free_callback)(void *handle, PFN_MonoMethodFreeCb cb);
typedef uint32_t (*PFN_mono_method_get_token)(void *method);
typedef void *(*PFN_mono_method_get_class)(void *method);
typedef void *(*PFN_mono_class_get_type)(void *klass);
typedef void *(*PFN_mono_class_get_image)(void *klass);
typedef int (*PFN_mono_image_is_dynamic)(void *image);

static PFN_mono_profiler_create fn_profiler_create = NULL;
static PFN_mono_profiler_set_jit_done_callback fn_set_jit_done_cb = NULL;
static PFN_mono_profiler_set_method_free_callback fn_set_method_free_cb = NULL;
static PFN_mono_method_get_token fn_method_get_token = NULL;
static PFN_mono_method_get_class fn_method_get_class = NULL;
static PFN_mono_class_get_type fn_class_get_type = NULL;
static PFN_mono_class_get_image fn_class_get_image = NULL;
static PFN_mono_image_is_dynamic fn_image_is_dynamic = NULL;

static SRWLOCK g_lifecycle_lock = SRWLOCK_INIT;
static SRWLOCK g_queue_lock = SRWLOCK_INIT;
static EfJitQueue g_queue;

static void *g_profiler_handle = NULL;
static int g_installed = 0;
static int g_callbacks_attached = 0;
static DWORD g_suppress_tls = TLS_OUT_OF_INDEXES;

static volatile LONG g_recording = 0;
static volatile LONG g_phase = EF_JIT_PHASE_MENU;
static volatile LONG g_main_tid = 0;

static char g_last_error[256] = "";

static void set_error(const char *msg)
{
    if (msg == NULL)
    {
        g_last_error[0] = '\0';
        return;
    }
    size_t len = strlen(msg);
    if (len >= sizeof(g_last_error))
        len = sizeof(g_last_error) - 1;
    memcpy(g_last_error, msg, len);
    g_last_error[len] = '\0';
}

static FARPROC resolve_mono_export(HMODULE mono, const char *name)
{
    FARPROC p = GetProcAddress(mono, name);
    if (p == NULL)
    {
        char buf[256];
        const char *prefix = "Missing Mono export: ";
        size_t plen = strlen(prefix);
        size_t nlen = strlen(name);
        if (plen + nlen >= sizeof(buf))
            nlen = sizeof(buf) - plen - 1;
        memcpy(buf, prefix, plen);
        memcpy(buf + plen, name, nlen);
        buf[plen + nlen] = '\0';
        set_error(buf);
    }
    return p;
}

static void on_jit_done(void *prof, void *method, void *jinfo)
{
    (void)prof;
    (void)jinfo;

    if (InterlockedCompareExchange(&g_recording, 0, 0) == 0)
        return;
    if (method == NULL)
        return;
    if (g_suppress_tls != TLS_OUT_OF_INDEXES && (intptr_t)TlsGetValue(g_suppress_tls) > 0)
        return;

    if (fn_method_get_token(method) == 0)
        return;
    void *klass = fn_method_get_class(method);
    if (klass == NULL)
        return;
    void *image = fn_class_get_image(klass);
    if (image == NULL || fn_image_is_dynamic(image) != 0)
        return;

    uint32_t flags = 0;
    LONG main_tid = InterlockedCompareExchange(&g_main_tid, 0, 0);
    if (main_tid != 0 && (DWORD)main_tid == GetCurrentThreadId())
        flags |= EF_JIT_FLAG_MAIN_THREAD;
    if (InterlockedCompareExchange(&g_phase, 0, 0) == EF_JIT_PHASE_RAID)
        flags |= EF_JIT_FLAG_IN_RAID;

    AcquireSRWLockExclusive(&g_queue_lock);
    queue_record(&g_queue, method, flags);
    ReleaseSRWLockExclusive(&g_queue_lock);
}

static void on_method_free(void *prof, void *method)
{
    (void)prof;
    if (method == NULL || InterlockedCompareExchange(&g_recording, 0, 0) == 0)
        return;

    AcquireSRWLockExclusive(&g_queue_lock);
    queue_scrub_freed(&g_queue, method);
    ReleaseSRWLockExclusive(&g_queue_lock);
}

/* -------------------------------------------------------------------------
 * Exported C ABI
 * ------------------------------------------------------------------------- */

EXPORT int EngineFixesJitRecordSize(void)
{
    return (int)sizeof(EfJitRecord);
}

EXPORT const char *EngineFixesJitLastError(void)
{
    return g_last_error;
}

EXPORT int EngineFixesJitInstall(void)
{
    AcquireSRWLockExclusive(&g_lifecycle_lock);
    if (g_installed)
    {
        ReleaseSRWLockExclusive(&g_lifecycle_lock);
        return 1;
    }

    set_error("");
    HMODULE mono = GetModuleHandleW(L"mono-2.0-bdwgc.dll");
    if (mono == NULL)
    {
        set_error("mono-2.0-bdwgc.dll is not loaded in this process.");
        ReleaseSRWLockExclusive(&g_lifecycle_lock);
        return 0;
    }

    union { FARPROC raw; PFN_mono_profiler_create fn; } p_create;
    union { FARPROC raw; PFN_mono_profiler_set_jit_done_callback fn; } p_set_done;
    union { FARPROC raw; PFN_mono_profiler_set_method_free_callback fn; } p_set_free;
    union { FARPROC raw; PFN_mono_method_get_token fn; } p_tok;
    union { FARPROC raw; PFN_mono_method_get_class fn; } p_cls;
    union { FARPROC raw; PFN_mono_class_get_type fn; } p_type;
    union { FARPROC raw; PFN_mono_class_get_image fn; } p_img;
    union { FARPROC raw; PFN_mono_image_is_dynamic fn; } p_dyn;

    if ((p_create.raw = resolve_mono_export(mono, "mono_profiler_create")) == NULL
        || (p_set_done.raw = resolve_mono_export(mono, "mono_profiler_set_jit_done_callback")) == NULL
        || (p_set_free.raw = resolve_mono_export(mono, "mono_profiler_set_method_free_callback")) == NULL
        || (p_tok.raw = resolve_mono_export(mono, "mono_method_get_token")) == NULL
        || (p_cls.raw = resolve_mono_export(mono, "mono_method_get_class")) == NULL
        || (p_type.raw = resolve_mono_export(mono, "mono_class_get_type")) == NULL
        || (p_img.raw = resolve_mono_export(mono, "mono_class_get_image")) == NULL
        || (p_dyn.raw = resolve_mono_export(mono, "mono_image_is_dynamic")) == NULL)
    {
        ReleaseSRWLockExclusive(&g_lifecycle_lock);
        return 0;
    }

    DWORD tls = TlsAlloc();
    if (tls == TLS_OUT_OF_INDEXES)
    {
        set_error("TlsAlloc failed for JIT profiler suppression slot.");
        ReleaseSRWLockExclusive(&g_lifecycle_lock);
        return 0;
    }

    if (!queue_init(&g_queue, EF_JIT_INIT_SEEN_CAP, EF_JIT_INIT_PENDING_CAP))
    {
        TlsFree(tls);
        set_error("Out of memory allocating JIT profiler tables.");
        ReleaseSRWLockExclusive(&g_lifecycle_lock);
        return 0;
    }

    fn_profiler_create = p_create.fn;
    fn_set_jit_done_cb = p_set_done.fn;
    fn_set_method_free_cb = p_set_free.fn;
    fn_method_get_token = p_tok.fn;
    fn_method_get_class = p_cls.fn;
    fn_class_get_type = p_type.fn;
    fn_class_get_image = p_img.fn;
    fn_image_is_dynamic = p_dyn.fn;
    g_suppress_tls = tls;

    void *handle = fn_profiler_create(NULL);
    if (handle == NULL)
    {
        queue_destroy(&g_queue);
        TlsFree(tls);
        g_suppress_tls = TLS_OUT_OF_INDEXES;
        set_error("mono_profiler_create returned NULL.");
        ReleaseSRWLockExclusive(&g_lifecycle_lock);
        return 0;
    }

    g_profiler_handle = handle;
    g_callbacks_attached = 0;
    InterlockedExchange(&g_recording, 0);
    InterlockedExchange(&g_phase, EF_JIT_PHASE_MENU);
    g_installed = 1;

    ReleaseSRWLockExclusive(&g_lifecycle_lock);
    return 1;
}

EXPORT void EngineFixesJitMarkMainThread(void)
{
    InterlockedExchange(&g_main_tid, (LONG)GetCurrentThreadId());
}

EXPORT void EngineFixesJitSetRecording(int enabled)
{
    AcquireSRWLockExclusive(&g_lifecycle_lock);
    if (!g_installed || g_profiler_handle == NULL)
    {
        ReleaseSRWLockExclusive(&g_lifecycle_lock);
        return;
    }

    if (enabled != 0)
    {
        InterlockedExchange(&g_recording, 1);
        if (!g_callbacks_attached)
        {
            fn_set_method_free_cb(g_profiler_handle, on_method_free);
            fn_set_jit_done_cb(g_profiler_handle, on_jit_done);
            g_callbacks_attached = 1;
        }
    }
    else
    {
        InterlockedExchange(&g_recording, 0);
        if (g_callbacks_attached)
        {
            fn_set_jit_done_cb(g_profiler_handle, NULL);
            fn_set_method_free_cb(g_profiler_handle, NULL);
            g_callbacks_attached = 0;
        }
    }

    ReleaseSRWLockExclusive(&g_lifecycle_lock);
}

EXPORT void EngineFixesJitUninstall(void)
{
    EngineFixesJitSetRecording(0);

    AcquireSRWLockExclusive(&g_queue_lock);
    if (g_queue.pending != NULL)
        queue_discard_pending(&g_queue);
    ReleaseSRWLockExclusive(&g_queue_lock);
}

EXPORT void EngineFixesJitSetPhase(int phase)
{
    InterlockedExchange(&g_phase, (phase == EF_JIT_PHASE_RAID) ? EF_JIT_PHASE_RAID : EF_JIT_PHASE_MENU);
}

EXPORT void EngineFixesJitSetThreadSuppressed(int suppressed)
{
    if (g_suppress_tls == TLS_OUT_OF_INDEXES)
        return;

    intptr_t depth = (intptr_t)TlsGetValue(g_suppress_tls);
    if (suppressed != 0)
        depth++;
    else if (depth > 0)
        depth--;
    TlsSetValue(g_suppress_tls, (LPVOID)depth);
}

EXPORT int EngineFixesJitDrain(EfJitRecord *out_buf, int capacity)
{
    if (out_buf == NULL || capacity <= 0)
        return 0;

    AcquireSRWLockExclusive(&g_queue_lock);
    int n = queue_drain(&g_queue, out_buf, capacity);
    ReleaseSRWLockExclusive(&g_queue_lock);
    return n;
}

EXPORT void EngineFixesJitDiscardPending(void)
{
    AcquireSRWLockExclusive(&g_queue_lock);
    if (g_queue.pending != NULL)
        queue_discard_pending(&g_queue);
    ReleaseSRWLockExclusive(&g_queue_lock);
}

EXPORT void *EngineFixesJitMethodDeclaringType(void *method)
{
    if (method == NULL || fn_method_get_class == NULL || fn_class_get_type == NULL)
        return NULL;
    void *klass = fn_method_get_class(method);
    if (klass == NULL)
        return NULL;
    return fn_class_get_type(klass);
}

EXPORT uint64_t EngineFixesJitDroppedCount(void)
{
    AcquireSRWLockExclusive(&g_queue_lock);
    uint64_t d = g_queue.dropped;
    ReleaseSRWLockExclusive(&g_queue_lock);
    return d;
}

/* Isolated offline self-test exercising the production hash-table, tier promotion,
 * rehash growth, freed-method scrub, compaction, and bounded drain without Mono. */
EXPORT int EngineFixesJitSelfTestQueue(void)
{
    EfJitQueue q;
    if (!queue_init(&q, 16, 8))
        return 0;

    int ok = 1;
    EfJitRecord buf[32];

    /* 1. Dedup + tier-0 promotion (must have MAIN_THREAD and IN_RAID on the SAME event) */
    void *m1 = (void *)(uintptr_t)0x1000;
    void *m2 = (void *)(uintptr_t)0x2000;
    queue_record(&q, m1, EF_JIT_FLAG_MAIN_THREAD);            /* tier 1 */
    queue_record(&q, m1, EF_JIT_FLAG_MAIN_THREAD);            /* duplicate -> ignored */
    queue_record(&q, m1, EF_JIT_FLAG_IN_RAID);                /* worker raid -> must NOT promote */
    queue_record(&q, m1, EF_JIT_TIER0_MASK);                  /* main+raid -> promoted! */
    queue_record(&q, m1, EF_JIT_TIER0_MASK);                  /* already tier 0 -> ignored */
    queue_record(&q, m2, EF_JIT_FLAG_IN_RAID);                /* tier 1 */

    int n = queue_drain(&q, buf, 32);
    if (n != 3 || buf[0].method != m1 || buf[0].flags != EF_JIT_FLAG_MAIN_THREAD
        || buf[1].method != m1 || buf[1].flags != EF_JIT_TIER0_MASK
        || buf[2].method != m2 || buf[2].flags != EF_JIT_FLAG_IN_RAID
        || buf[0].reserved != 0 || buf[1].reserved != 0)
        ok = 0;

    /* 2. Freed-method scrub */
    void *m3 = (void *)(uintptr_t)0x3000;
    void *m4 = (void *)(uintptr_t)0x4000;
    queue_record(&q, m3, EF_JIT_TIER0_MASK);
    queue_record(&q, m4, EF_JIT_FLAG_MAIN_THREAD);
    queue_scrub_freed(&q, m3);
    queue_scrub_freed(&q, (void *)(uintptr_t)0x9999); /* unseen -> no-op */
    n = queue_drain(&q, buf, 32);
    if (n != 1 || buf[0].method != m4)
        ok = 0;

    /* 3. Re-insert after scrub (reuses tombstone) + growth past initial seen & pending caps */
    queue_record(&q, m3, EF_JIT_FLAG_MAIN_THREAD);
    for (uintptr_t i = 0; i < 64; i++)
        queue_record(&q, (void *)(0x10000u + i * 16u), EF_JIT_TIER0_MASK);

    int total = 0;
    while ((n = queue_drain(&q, buf, 11)) > 0)
        total += n;
    if (total != 65 || q.seen_cap <= 16 || q.pending_cap < 64 || q.dropped != 0)
        ok = 0;

    queue_destroy(&q);
    return ok;
}

#else

EXPORT int EngineFixesJitRecordSize(void) { return (int)sizeof(EfJitRecord); }
EXPORT const char *EngineFixesJitLastError(void) { return "Unsupported platform"; }
EXPORT int EngineFixesJitInstall(void) { return 0; }
EXPORT void EngineFixesJitMarkMainThread(void) {}
EXPORT void EngineFixesJitSetRecording(int enabled) { (void)enabled; }
EXPORT void EngineFixesJitUninstall(void) {}
EXPORT void EngineFixesJitSetPhase(int phase) { (void)phase; }
EXPORT void EngineFixesJitSetThreadSuppressed(int suppressed) { (void)suppressed; }
EXPORT int EngineFixesJitDrain(EfJitRecord *out_buf, int capacity) { (void)out_buf; (void)capacity; return 0; }
EXPORT void EngineFixesJitDiscardPending(void) {}
EXPORT void *EngineFixesJitMethodDeclaringType(void *method) { (void)method; return NULL; }
EXPORT uint64_t EngineFixesJitDroppedCount(void) { return 0; }
EXPORT int EngineFixesJitSelfTestQueue(void) { return 0; }

#endif
