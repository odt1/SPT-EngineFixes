// Pure C11 Mono domain reflection type_hash accelerator for EngineFixes (MSYS2 UCRT64, zero C++ CRT).
//
// Root cause verified in EFT 0.16.9.40743 mono-2.0-bdwgc.dll (RSDS 84118EDF9E7A43D6B39AAD583715AA2F1,
// SizeOfImage 0xA53000, TimeDateStamp 0x66830118):
// - domain->memory_manager->type_hash is an open-addressing linear-probing MonoGHashTable keyed by
//   MonoType* using mono_metadata_type_hash (0x191450) and mono_metadata_type_equal (0x192230,
//   which tail-calls do_mono_metadata_type_equal(t1, t2, signature_only=0)).
// - mono_metadata_generic_param_hash (0x1915A0) ignores p->owner and hashes sequential per-assembly
//   tokens (0x2A000001..N), or (p->num << 2) for anonymous containers, while signature_only=0 equality
//   requires p1->owner == p2->owner. Across ~170 modded assemblies this produces massive linear-probing
//   primary clusters (thousands of entries per bucket), burning >75 s of CPU during cold boot.
// - Replacing ONLY domain->memory_manager->type_hash->hash_func (never global mono_metadata_type_hash)
//   with a signature_only=0-sound splitmix64/fmix32 hash and rehashing under Mono's own lock order
//   (mono_loader_lock -> mono_domain_lock) collapses probe chains to O(1) while staying 100% live A/B
//   reversible.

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

/* Frozen-platform RVAs in mono-2.0-bdwgc.dll (84118EDF9E7A43D6B39AAD583715AA2F1) */
#define MONO_RVA_GET_ROOT_DOMAIN 0x0A71B0u
#define MONO_RVA_DOMAIN_LOCK     0x0A9F20u
#define MONO_RVA_DOMAIN_UNLOCK   0x0AA020u
#define MONO_RVA_LOADER_LOCK     0x153C10u
#define MONO_RVA_LOADER_UNLOCK   0x153D70u
#define MONO_RVA_TYPE_HASH       0x191450u
#define MONO_RVA_TYPE_EQUAL      0x192230u
#define MONO_RVA_REHASH          0x1B8C70u

/* Verified PDB struct offsets in mono-2.0-bdwgc.dll */
#define OFF_DOMAIN_MEM_MANAGER     0x248u
#define OFF_MM_DOMAIN              0x000u
#define OFF_MM_TYPE_HASH           0x060u

#define OFF_TYPE_DATA              0x000u
#define OFF_TYPE_ATTRS             0x008u

#define OFF_CLASS_KIND             0x01Bu
#define OFF_CLASS_IMAGE            0x040u
#define OFF_CLASS_BYVAL_ARG        0x0B8u
#define OFF_CLASS_GINST_GCLASS     0x0F0u
#define OFF_CLASS_GTD_GCONTAINER   0x110u

#define OFF_IMAGE_DYNAMIC_BYTE     0x01Cu

#define OFF_GCLASS_CONTAINER       0x000u
#define OFF_GCLASS_CLASS_INST      0x008u

#define OFF_GCONTAINER_CLASS_INST  0x000u

#define OFF_GINST_META             0x004u
#define OFF_GINST_ARGV             0x008u

#define OFF_GPARAM_OWNER           0x000u
#define OFF_GPARAM_NUM             0x008u
#define OFF_GPARAM_CONSTRAINT      0x010u

#define OFF_ARRAY_EKLASS           0x000u
#define OFF_ARRAY_RANK             0x008u

#define MONO_CLASS_KIND_GTD        2u
#define MONO_CLASS_KIND_GINST      3u

#define MONO_TYPE_PTR              0x0Fu
#define MONO_TYPE_VALUETYPE        0x11u
#define MONO_TYPE_CLASS            0x12u
#define MONO_TYPE_VAR              0x13u
#define MONO_TYPE_ARRAY            0x14u
#define MONO_TYPE_GENERICINST      0x15u
#define MONO_TYPE_SZARRAY          0x1Du
#define MONO_TYPE_MVAR             0x1Eu

#define HASH_MAX_DEPTH             16

typedef uint32_t (*PFN_MonoHashFunc)(const void *key);
typedef int32_t (*PFN_MonoEqualFunc)(const void *a, const void *b);

/* Exact layout of _MonoGHashTable (size = 80 bytes) */
typedef struct MonoGHashTable
{
    PFN_MonoHashFunc hash_func;       /* +0x00 */
    PFN_MonoEqualFunc key_equal_func; /* +0x08 */
    void **keys;                      /* +0x10 */
    void **values;                    /* +0x18 */
    int32_t table_size;               /* +0x20 */
    int32_t in_use;                   /* +0x24 */
    void (*value_destroy_func)(void *); /* +0x28 */
    void (*key_destroy_func)(void *);   /* +0x30 */
    int32_t gc_type;                  /* +0x38 */
    int32_t source;                   /* +0x3C */
    void *key;                        /* +0x40 */
    const char *msg;                  /* +0x48 */
} MonoGHashTable;

_Static_assert(sizeof(MonoGHashTable) == 80, "MonoGHashTable ABI size must be 80 bytes");

typedef void *(*PFN_mono_get_root_domain)(void);
typedef void (*PFN_mono_domain_lock)(void *domain);
typedef void (*PFN_mono_domain_unlock)(void *domain);
typedef void (*PFN_mono_loader_lock)(void);
typedef void (*PFN_mono_loader_unlock)(void);
typedef void (*PFN_mono_ghash_rehash)(MonoGHashTable *hash);

static inline uint32_t fmix32(uint32_t h)
{
    h ^= h >> 16;
    h *= 0x85EBCA6Bu;
    h ^= h >> 13;
    h *= 0xC2B2AE35u;
    h ^= h >> 16;
    return h;
}

static inline uint32_t hash_ptr64(uintptr_t p)
{
    uint64_t x = (uint64_t)p;
    x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9ULL;
    x = (x ^ (x >> 27)) * 0x94D049BB133111EBULL;
    x ^= x >> 31;
    return (uint32_t)(x ^ (x >> 32));
}

static inline uint32_t read_u32(const uint8_t *p)
{
    uint32_t v;
    memcpy(&v, p, sizeof(v));
    return v;
}

static inline uint16_t read_u16(const uint8_t *p)
{
    uint16_t v;
    memcpy(&v, p, sizeof(v));
    return v;
}

static inline const uint8_t *read_ptr(const uint8_t *p)
{
    const uint8_t *v;
    memcpy(&v, p, sizeof(v));
    return v;
}

static uint32_t hash_type_rec(const uint8_t *t, int depth);
static uint32_t hash_class_rec(const uint8_t *klass, int depth);

static uint32_t hash_generic_param_rec(const uint8_t *gp, int depth)
{
    if (gp == NULL || depth > HASH_MAX_DEPTH)
        return 0x517CC1B7u;

    const uint8_t *owner = read_ptr(gp + OFF_GPARAM_OWNER);
    uint16_t num = read_u16(gp + OFF_GPARAM_NUM);
    const uint8_t *constraint = read_ptr(gp + OFF_GPARAM_CONSTRAINT);

    uint32_t h = hash_ptr64((uintptr_t)owner) ^ ((uint32_t)num * 0x9E3779B1u);
    if (constraint != NULL)
        h = fmix32(h) ^ hash_type_rec(constraint, depth + 1);
    return fmix32(h);
}

static uint32_t hash_generic_inst_rec(const uint8_t *ginst, int depth)
{
    if (ginst == NULL || depth > HASH_MAX_DEPTH)
        return 0x6C8E9CF5u;

    uint32_t meta = read_u32(ginst + OFF_GINST_META);
    uint32_t argc = meta & 0x003FFFFFu;
    uint32_t is_open = (meta >> 22) & 1u;

    uint32_t h = (argc * 0x9E3779B1u) ^ (is_open * 0x85EBCA6Bu);
    const uint8_t *argv_bytes = ginst + OFF_GINST_ARGV;
    for (uint32_t i = 0; i < argc; i++)
    {
        const uint8_t *arg = read_ptr(argv_bytes + ((size_t)i * sizeof(void *)));
        h = fmix32(h ^ (i * 0x27D4EB2Du)) ^ hash_type_rec(arg, depth + 1);
    }
    return fmix32(h);
}

static uint32_t hash_generic_class_rec(const uint8_t *gclass, int depth)
{
    if (gclass == NULL || depth > HASH_MAX_DEPTH)
        return 0x3C6EF372u;

    /* container_class is a GTD; under signature_only=0 two GTDs are equal iff pointer-equal.
       Both GINST and GTD call hash_generic_inst_rec at depth + 1 so GINST == GTD matches identically.
       Dynamic TypeBuilders mutate in-place from DEF (kind=1) to GTD (kind=2) inside reflection_init_generic_class
       without removing non-GENERICINST entries from type_hash, so dynamic containers hash by pointer only. */
    const uint8_t *container = read_ptr(gclass + OFF_GCLASS_CONTAINER);
    if (container != NULL)
    {
        const uint8_t *cimg = read_ptr(container + OFF_CLASS_IMAGE);
        if (cimg != NULL && (cimg[OFF_IMAGE_DYNAMIC_BYTE] & 1u) != 0)
            return hash_ptr64((uintptr_t)container);
    }
    const uint8_t *class_inst = read_ptr(gclass + OFF_GCLASS_CLASS_INST);
    return fmix32(hash_ptr64((uintptr_t)container) ^ hash_generic_inst_rec(class_inst, depth + 1));
}

static uint32_t hash_class_rec(const uint8_t *klass, int depth)
{
    if (klass == NULL || depth > HASH_MAX_DEPTH)
        return 0xA54FF53Au;

    uint8_t kind = klass[OFF_CLASS_KIND];
    if (kind == MONO_CLASS_KIND_GINST)
    {
        const uint8_t *gclass = read_ptr(klass + OFF_CLASS_GINST_GCLASS);
        return hash_generic_class_rec(gclass, depth);
    }
    if (kind == MONO_CLASS_KIND_GTD)
    {
        const uint8_t *image = read_ptr(klass + OFF_CLASS_IMAGE);
        if (image != NULL && (image[OFF_IMAGE_DYNAMIC_BYTE] & 1u) != 0)
            return hash_ptr64((uintptr_t)klass);
        const uint8_t *gcontainer = read_ptr(klass + OFF_CLASS_GTD_GCONTAINER);
        const uint8_t *class_inst = (gcontainer != NULL) ? read_ptr(gcontainer + OFF_GCONTAINER_CLASS_INST) : NULL;
        return fmix32(hash_ptr64((uintptr_t)klass) ^ hash_generic_inst_rec(class_inst, depth + 1));
    }

    uint8_t byval_type = klass[OFF_CLASS_BYVAL_ARG + 0x0Au];
    if (byval_type == MONO_TYPE_VAR || byval_type == MONO_TYPE_MVAR)
    {
        const uint8_t *gp = read_ptr(klass + OFF_CLASS_BYVAL_ARG + OFF_TYPE_DATA);
        return fmix32(((uint32_t)byval_type * 0x85EBCA6Bu) ^ hash_generic_param_rec(gp, depth + 1));
    }

    /* DEF, ARRAY, POINTER, etc.: mono_metadata_class_equal(..., signature_only=0) reduces to c1 == c2. */
    return hash_ptr64((uintptr_t)klass);
}

static uint32_t hash_type_rec(const uint8_t *t, int depth)
{
    if (t == NULL || depth > HASH_MAX_DEPTH)
        return 0x9E3779B9u;

    uint32_t attrs = read_u32(t + OFF_TYPE_ATTRS);
    uint8_t type = (uint8_t)((attrs >> 16) & 0xFFu);
    uint32_t byref_bit = (attrs >> 19) & 0x40u;
    uint32_t tag = (uint32_t)type | byref_bit;

    switch (type)
    {
        case MONO_TYPE_PTR:
        {
            const uint8_t *inner = read_ptr(t + OFF_TYPE_DATA);
            return fmix32((tag * 0x85EBCA6Bu) ^ hash_type_rec(inner, depth + 1));
        }

        case MONO_TYPE_VALUETYPE:
        case MONO_TYPE_CLASS:
        case MONO_TYPE_SZARRAY:
        {
            const uint8_t *klass = read_ptr(t + OFF_TYPE_DATA);
            uint32_t eff_tag = tag;
            if (klass != NULL)
            {
                const uint8_t *image = read_ptr(klass + OFF_CLASS_IMAGE);
                if (image != NULL && (image[OFF_IMAGE_DYNAMIC_BYTE] & 1u) != 0)
                    eff_tag = byref_bit; /* Preserve Mono's dynamic TypeBuilder CLASS->VALUETYPE invariant */
            }
            return fmix32((eff_tag * 0x85EBCA6Bu) ^ hash_class_rec(klass, depth + 1));
        }

        case MONO_TYPE_VAR:
        case MONO_TYPE_MVAR:
        {
            const uint8_t *gp = read_ptr(t + OFF_TYPE_DATA);
            return fmix32((tag * 0x85EBCA6Bu) ^ hash_generic_param_rec(gp, depth + 1));
        }

        case MONO_TYPE_ARRAY:
        {
            const uint8_t *arr = read_ptr(t + OFF_TYPE_DATA);
            if (arr == NULL)
                return fmix32(tag * 0x85EBCA6Bu);
            const uint8_t *eklass = read_ptr(arr + OFF_ARRAY_EKLASS);
            uint8_t rank = arr[OFF_ARRAY_RANK];
            return fmix32(((tag ^ ((uint32_t)rank << 8)) * 0x85EBCA6Bu) ^ hash_class_rec(eklass, depth + 1));
        }

        case MONO_TYPE_GENERICINST:
        {
            const uint8_t *gclass = read_ptr(t + OFF_TYPE_DATA);
            return fmix32((tag * 0x85EBCA6Bu) ^ hash_generic_class_rec(gclass, depth + 1));
        }

        default:
            return fmix32(tag * 0x85EBCA6Bu);
    }
}

static uint32_t odt_domain_type_hash(const void *key)
{
    return hash_type_rec((const uint8_t *)key, 0);
}

static uint32_t compute_max_chain(const MonoGHashTable *th)
{
    if (th == NULL || th->keys == NULL || th->table_size <= 0 || th->hash_func == NULL)
        return 0u;

    uint32_t tsize = (uint32_t)th->table_size;
    uint32_t max_chain = 0u;
    for (uint32_t i = 0; i < tsize; i++)
    {
        const void *k = th->keys[i];
        if (k == NULL)
            continue;
        uint32_t home = th->hash_func(k) % tsize;
        uint32_t dist = (i >= home) ? (i - home) : (tsize - home + i);
        if (dist > max_chain)
            max_chain = dist;
    }
    return max_chain;
}

#ifdef _WIN32

static SRWLOCK g_typehash_lock = SRWLOCK_INIT;
static int g_th_inited = 0;
static void *g_mono_base = NULL;
static void *g_root_domain = NULL;
static MonoGHashTable *g_type_hash = NULL;

static PFN_mono_get_root_domain fn_get_root_domain = NULL;
static PFN_mono_domain_lock fn_domain_lock = NULL;
static PFN_mono_domain_unlock fn_domain_unlock = NULL;
static PFN_mono_loader_lock fn_loader_lock = NULL;
static PFN_mono_loader_unlock fn_loader_unlock = NULL;
static PFN_mono_ghash_rehash fn_rehash = NULL;
static PFN_MonoHashFunc fn_orig_type_hash = NULL;
static PFN_MonoEqualFunc fn_orig_type_equal = NULL;

static char g_th_error[256] = "";

static void th_set_error(const char *msg)
{
    if (msg == NULL)
    {
        g_th_error[0] = '\0';
        return;
    }
    size_t len = strlen(msg);
    if (len >= sizeof(g_th_error))
        len = sizeof(g_th_error) - 1;
    memcpy(g_th_error, msg, len);
    g_th_error[len] = '\0';
}

static int verify_prefix(const uint8_t *base, uint32_t rva, const uint8_t *expected, size_t len)
{
    return memcmp(base + rva, expected, len) == 0;
}

EXPORT const char *EngineFixesMonoTypeHashLastError(void)
{
    return g_th_error;
}

EXPORT int EngineFixesMonoTypeHashInit(void *mono_base)
{
    AcquireSRWLockExclusive(&g_typehash_lock);

    if (g_th_inited)
    {
        int same = (mono_base == g_mono_base);
        if (!same)
            th_set_error("EngineFixesMonoTypeHashInit called with different mono_base.");
        ReleaseSRWLockExclusive(&g_typehash_lock);
        return same ? 1 : 0;
    }

    th_set_error("");
    if (mono_base == NULL)
    {
        th_set_error("mono_base is NULL.");
        ReleaseSRWLockExclusive(&g_typehash_lock);
        return 0;
    }

    const uint8_t *base = (const uint8_t *)mono_base;
    HMODULE hMono = (HMODULE)mono_base;

    /* 1. Cross-check PE exports against frozen RVAs */
    FARPROC exp_root = GetProcAddress(hMono, "mono_get_root_domain");
    FARPROC exp_hash = GetProcAddress(hMono, "mono_metadata_type_hash");
    FARPROC exp_eq   = GetProcAddress(hMono, "mono_metadata_type_equal");
    if ((const uint8_t *)exp_root != base + MONO_RVA_GET_ROOT_DOMAIN
        || (const uint8_t *)exp_hash != base + MONO_RVA_TYPE_HASH
        || (const uint8_t *)exp_eq != base + MONO_RVA_TYPE_EQUAL)
    {
        th_set_error("Mono export RVA mismatch (unsupported mono-2.0-bdwgc.dll build).");
        ReleaseSRWLockExclusive(&g_typehash_lock);
        return 0;
    }

    /* 2. Byte-verify internal function prologues (belt-and-suspenders on top of RSDS check) */
    static const uint8_t p_dom_lock[]   = { 0x40, 0x53, 0x48, 0x83, 0xEC, 0x30, 0x83, 0x79, 0x28, 0x00 };
    static const uint8_t p_dom_unlock[] = { 0x83, 0x79, 0x28, 0x00, 0x74, 0x07 };
    static const uint8_t p_ldr_lock[]   = { 0x40, 0x53, 0x48, 0x83, 0xEC, 0x30, 0x83, 0x3D };
    static const uint8_t p_ldr_unlock[] = { 0x48, 0x83, 0xEC, 0x28, 0x83, 0x3D };
    static const uint8_t p_rehash[]     = { 0x48, 0x89, 0x5C, 0x24, 0x08, 0x48, 0x89, 0x6C, 0x24, 0x10 };

    if (!verify_prefix(base, MONO_RVA_DOMAIN_LOCK, p_dom_lock, sizeof(p_dom_lock))
        || !verify_prefix(base, MONO_RVA_DOMAIN_UNLOCK, p_dom_unlock, sizeof(p_dom_unlock))
        || !verify_prefix(base, MONO_RVA_LOADER_LOCK, p_ldr_lock, sizeof(p_ldr_lock))
        || !verify_prefix(base, MONO_RVA_LOADER_UNLOCK, p_ldr_unlock, sizeof(p_ldr_unlock))
        || !verify_prefix(base, MONO_RVA_REHASH, p_rehash, sizeof(p_rehash)))
    {
        th_set_error("Internal Mono function prologue mismatch.");
        ReleaseSRWLockExclusive(&g_typehash_lock);
        return 0;
    }

    union { const void *p; PFN_mono_get_root_domain fn; } u_root   = { base + MONO_RVA_GET_ROOT_DOMAIN };
    union { const void *p; PFN_mono_domain_lock fn; }     u_dlock  = { base + MONO_RVA_DOMAIN_LOCK };
    union { const void *p; PFN_mono_domain_unlock fn; }   u_dunl   = { base + MONO_RVA_DOMAIN_UNLOCK };
    union { const void *p; PFN_mono_loader_lock fn; }     u_llock  = { base + MONO_RVA_LOADER_LOCK };
    union { const void *p; PFN_mono_loader_unlock fn; }   u_lunl   = { base + MONO_RVA_LOADER_UNLOCK };
    union { const void *p; PFN_mono_ghash_rehash fn; }    u_rehash = { base + MONO_RVA_REHASH };
    union { const void *p; PFN_MonoHashFunc fn; }         u_hash   = { base + MONO_RVA_TYPE_HASH };
    union { const void *p; PFN_MonoEqualFunc fn; }        u_eq     = { base + MONO_RVA_TYPE_EQUAL };

    void *root = u_root.fn();
    if (root == NULL)
    {
        th_set_error("mono_get_root_domain() returned NULL.");
        ReleaseSRWLockExclusive(&g_typehash_lock);
        return 0;
    }

    const uint8_t *mm = read_ptr((const uint8_t *)root + OFF_DOMAIN_MEM_MANAGER);
    if (mm == NULL)
    {
        th_set_error("root_domain->memory_manager is NULL.");
        ReleaseSRWLockExclusive(&g_typehash_lock);
        return 0;
    }

    const uint8_t *mm_dom = read_ptr(mm + OFF_MM_DOMAIN);
    MonoGHashTable *th = (MonoGHashTable *)(uintptr_t)read_ptr(mm + OFF_MM_TYPE_HASH);
    if (mm_dom != (const uint8_t *)root || th == NULL)
    {
        th_set_error("MonoMemoryManager domain back-pointer or type_hash validation failed.");
        ReleaseSRWLockExclusive(&g_typehash_lock);
        return 0;
    }

    /* Validate live hash_func / key_equal_func under Mono's lock order */
    u_llock.fn();
    u_dlock.fn(root);
    int funcs_ok = (th->key_equal_func == u_eq.fn)
        && (th->hash_func == u_hash.fn || th->hash_func == odt_domain_type_hash);
    u_dunl.fn(root);
    u_lunl.fn();

    if (!funcs_ok)
    {
        th_set_error("type_hash function pointers do not match mono_metadata_type_hash/equal.");
        ReleaseSRWLockExclusive(&g_typehash_lock);
        return 0;
    }

    g_mono_base = mono_base;
    g_root_domain = root;
    g_type_hash = th;
    fn_get_root_domain = u_root.fn;
    fn_domain_lock = u_dlock.fn;
    fn_domain_unlock = u_dunl.fn;
    fn_loader_lock = u_llock.fn;
    fn_loader_unlock = u_lunl.fn;
    fn_rehash = u_rehash.fn;
    fn_orig_type_hash = u_hash.fn;
    fn_orig_type_equal = u_eq.fn;
    g_th_inited = 1;

    ReleaseSRWLockExclusive(&g_typehash_lock);
    return 1;
}

EXPORT int EngineFixesMonoTypeHashIsEnabled(void)
{
    AcquireSRWLockExclusive(&g_typehash_lock);
    if (!g_th_inited || g_type_hash == NULL || g_root_domain == NULL)
    {
        ReleaseSRWLockExclusive(&g_typehash_lock);
        return 0;
    }

    fn_loader_lock();
    fn_domain_lock(g_root_domain);
    const uint8_t *mm = read_ptr((const uint8_t *)g_root_domain + OFF_DOMAIN_MEM_MANAGER);
    int active = (mm != NULL
        && read_ptr(mm + OFF_MM_TYPE_HASH) == (const uint8_t *)g_type_hash
        && g_type_hash->hash_func == odt_domain_type_hash);
    fn_domain_unlock(g_root_domain);
    fn_loader_unlock();

    ReleaseSRWLockExclusive(&g_typehash_lock);
    return active;
}

EXPORT int EngineFixesMonoTypeHashSetEnabled(
    int enabled,
    uint32_t *out_in_use,
    uint32_t *out_table_size,
    uint32_t *out_max_chain_before,
    uint32_t *out_max_chain_after)
{
    AcquireSRWLockExclusive(&g_typehash_lock);
    if (!g_th_inited || g_type_hash == NULL || g_root_domain == NULL)
    {
        th_set_error("EngineFixesMonoTypeHashInit has not succeeded.");
        ReleaseSRWLockExclusive(&g_typehash_lock);
        return 0;
    }

    PFN_MonoHashFunc target = (enabled != 0) ? odt_domain_type_hash : fn_orig_type_hash;
    uint32_t in_use = 0u;
    uint32_t table_size = 0u;
    uint32_t max_before = 0u;
    uint32_t max_after = 0u;
    int ok = 1;

    fn_loader_lock();
    fn_domain_lock(g_root_domain);

    const uint8_t *mm = read_ptr((const uint8_t *)g_root_domain + OFF_DOMAIN_MEM_MANAGER);
    MonoGHashTable *th = g_type_hash;
    if (mm == NULL
        || read_ptr(mm + OFF_MM_TYPE_HASH) != (const uint8_t *)th
        || th->key_equal_func != fn_orig_type_equal
        || (th->hash_func != fn_orig_type_hash && th->hash_func != odt_domain_type_hash))
    {
        ok = 0;
    }
    else if (th->hash_func == target)
    {
        in_use = (th->in_use > 0) ? (uint32_t)th->in_use : 0u;
        table_size = (th->table_size > 0) ? (uint32_t)th->table_size : 0u;
        max_before = compute_max_chain(th);
        max_after = max_before;
    }
    else
    {
        max_before = compute_max_chain(th);
        th->hash_func = target;
        if (th->in_use > 0)
            fn_rehash(th);
        in_use = (th->in_use > 0) ? (uint32_t)th->in_use : 0u;
        table_size = (th->table_size > 0) ? (uint32_t)th->table_size : 0u;
        max_after = compute_max_chain(th);
    }

    fn_domain_unlock(g_root_domain);
    fn_loader_unlock();

    if (!ok)
        th_set_error("type_hash pointers were modified externally; refusing to swap.");

    if (out_in_use != NULL) *out_in_use = in_use;
    if (out_table_size != NULL) *out_table_size = table_size;
    if (out_max_chain_before != NULL) *out_max_chain_before = max_before;
    if (out_max_chain_after != NULL) *out_max_chain_after = max_after;

    ReleaseSRWLockExclusive(&g_typehash_lock);
    return ok;
}

#endif /* _WIN32 */

/* -------------------------------------------------------------------------
 * Isolated offline self-test exercising production odt_domain_type_hash on
 * synthetic Mono metadata structures (soundness, GINST==GTD identity,
 * dynamic TypeBuilder invariance, cyclic depth cap, and 10k collision test).
 * ------------------------------------------------------------------------- */

typedef struct
{
    uint8_t bytes[0x120];
} SynthClass;

typedef struct
{
    uint8_t bytes[0x10];
} SynthType;

typedef struct
{
    uint8_t bytes[0x38];
} SynthGParam;

typedef struct
{
    uint8_t bytes[0x30];
} SynthGClass;

typedef struct
{
    uint8_t bytes[0x30];
} SynthGContainer;

typedef struct
{
    uint8_t bytes[0x28]; /* header (8B) + up to 4 argv ptrs */
} SynthGInst;

typedef struct
{
    uint8_t bytes[0x20];
} SynthArray;

typedef struct
{
    uint8_t bytes[0x20];
} SynthImage;

static void write_ptr(uint8_t *dst, const void *ptr)
{
    memcpy(dst, &ptr, sizeof(ptr));
}

static void write_u32(uint8_t *dst, uint32_t v)
{
    memcpy(dst, &v, sizeof(v));
}

static void write_u16(uint8_t *dst, uint16_t v)
{
    memcpy(dst, &v, sizeof(v));
}

static void make_type(SynthType *t, const void *data, uint8_t kind, int byref)
{
    memset(t, 0, sizeof(*t));
    write_ptr(t->bytes + OFF_TYPE_DATA, data);
    uint32_t attrs = ((uint32_t)kind << 16) | (byref ? (1u << 25) : 0u);
    write_u32(t->bytes + OFF_TYPE_ATTRS, attrs);
}

EXPORT int EngineFixesMonoTypeHashSelfTest(void)
{
    /* 1. VAR / MVAR: same (owner, num, constraint) => same hash; different owner => distinct hash */
    SynthGContainer ownerA, ownerB;
    memset(&ownerA, 0, sizeof(ownerA));
    memset(&ownerB, 0, sizeof(ownerB));

    SynthGParam gpA1, gpA2, gpB1;
    memset(&gpA1, 0, sizeof(gpA1));
    memset(&gpA2, 0, sizeof(gpA2));
    memset(&gpB1, 0, sizeof(gpB1));

    write_ptr(gpA1.bytes + OFF_GPARAM_OWNER, &ownerA);
    write_u16(gpA1.bytes + OFF_GPARAM_NUM, 0);
    write_ptr(gpA2.bytes + OFF_GPARAM_OWNER, &ownerA);
    write_u16(gpA2.bytes + OFF_GPARAM_NUM, 0);
    write_ptr(gpB1.bytes + OFF_GPARAM_OWNER, &ownerB);
    write_u16(gpB1.bytes + OFF_GPARAM_NUM, 0);

    SynthType tVarA1, tVarA2, tVarB1, tVarA1ByRef;
    make_type(&tVarA1, &gpA1, MONO_TYPE_VAR, 0);
    make_type(&tVarA2, &gpA2, MONO_TYPE_VAR, 0);
    make_type(&tVarB1, &gpB1, MONO_TYPE_VAR, 0);
    make_type(&tVarA1ByRef, &gpA1, MONO_TYPE_VAR, 1);

    if (odt_domain_type_hash(&tVarA1) != odt_domain_type_hash(&tVarA2))
        return 0;
    if (odt_domain_type_hash(&tVarA1) == odt_domain_type_hash(&tVarB1))
        return 0;
    if (odt_domain_type_hash(&tVarA1) == odt_domain_type_hash(&tVarA1ByRef))
        return 0;

    /* 2. GINST == GTD soundness: a GINST with container_class==gtd and equal class_inst MUST hash identically */
    SynthImage staticImg;
    memset(&staticImg, 0, sizeof(staticImg));

    SynthGInst instGtd, instGinst;
    memset(&instGtd, 0, sizeof(instGtd));
    memset(&instGinst, 0, sizeof(instGinst));
    /* id differs (one interned id=42, one uninterned id=0), argc=1, is_open=1, argv[0]=&tVarA1 / &tVarA2 */
    write_u32(instGtd.bytes + 0x00, 42u);
    write_u32(instGtd.bytes + OFF_GINST_META, 1u | (1u << 22));
    write_ptr(instGtd.bytes + OFF_GINST_ARGV, &tVarA1);

    write_u32(instGinst.bytes + 0x00, 0u);
    write_u32(instGinst.bytes + OFF_GINST_META, 1u | (1u << 22));
    write_ptr(instGinst.bytes + OFF_GINST_ARGV, &tVarA2);

    SynthGContainer gtdContainer;
    memset(&gtdContainer, 0, sizeof(gtdContainer));
    write_ptr(gtdContainer.bytes + OFF_GCONTAINER_CLASS_INST, &instGtd);

    SynthClass clsGtd;
    memset(&clsGtd, 0, sizeof(clsGtd));
    clsGtd.bytes[OFF_CLASS_KIND] = MONO_CLASS_KIND_GTD;
    write_ptr(clsGtd.bytes + OFF_CLASS_IMAGE, &staticImg);
    write_ptr(clsGtd.bytes + OFF_CLASS_GTD_GCONTAINER, &gtdContainer);

    SynthGClass gclassObj;
    memset(&gclassObj, 0, sizeof(gclassObj));
    write_ptr(gclassObj.bytes + OFF_GCLASS_CONTAINER, &clsGtd);
    write_ptr(gclassObj.bytes + OFF_GCLASS_CLASS_INST, &instGinst);

    SynthClass clsGinst;
    memset(&clsGinst, 0, sizeof(clsGinst));
    clsGinst.bytes[OFF_CLASS_KIND] = MONO_CLASS_KIND_GINST;
    write_ptr(clsGinst.bytes + OFF_CLASS_IMAGE, &staticImg);
    write_ptr(clsGinst.bytes + OFF_CLASS_GINST_GCLASS, &gclassObj);

    SynthType tGtd, tGinst;
    make_type(&tGtd, &clsGtd, MONO_TYPE_CLASS, 0);
    make_type(&tGinst, &clsGinst, MONO_TYPE_CLASS, 0);
    if (odt_domain_type_hash(&tGtd) != odt_domain_type_hash(&tGinst))
        return 0;

    /* 3. SZARRAY over GPARAM class wrappers: two distinct MonoClass* wrapping equal MonoGenericParam */
    SynthClass clsGp1, clsGp2;
    memset(&clsGp1, 0, sizeof(clsGp1));
    memset(&clsGp2, 0, sizeof(clsGp2));
    clsGp1.bytes[OFF_CLASS_KIND] = 4u;
    clsGp2.bytes[OFF_CLASS_KIND] = 4u;
    write_ptr(clsGp1.bytes + OFF_CLASS_IMAGE, &staticImg);
    write_ptr(clsGp2.bytes + OFF_CLASS_IMAGE, &staticImg);
    write_ptr(clsGp1.bytes + OFF_CLASS_BYVAL_ARG + OFF_TYPE_DATA, &gpA1);
    write_u32(clsGp1.bytes + OFF_CLASS_BYVAL_ARG + OFF_TYPE_ATTRS, ((uint32_t)MONO_TYPE_VAR << 16));
    write_ptr(clsGp2.bytes + OFF_CLASS_BYVAL_ARG + OFF_TYPE_DATA, &gpA2);
    write_u32(clsGp2.bytes + OFF_CLASS_BYVAL_ARG + OFF_TYPE_ATTRS, ((uint32_t)MONO_TYPE_VAR << 16));

    SynthType tArr1, tArr2;
    make_type(&tArr1, &clsGp1, MONO_TYPE_SZARRAY, 0);
    make_type(&tArr2, &clsGp2, MONO_TYPE_SZARRAY, 0);
    if (odt_domain_type_hash(&tArr1) != odt_domain_type_hash(&tArr2))
        return 0;

    /* 4. Dynamic TypeBuilder CLASS -> VALUETYPE and DEF -> GTD in-place mutation invariance */
    SynthImage dynImg;
    memset(&dynImg, 0, sizeof(dynImg));
    dynImg.bytes[OFF_IMAGE_DYNAMIC_BYTE] = 1u;

    SynthClass clsDyn;
    memset(&clsDyn, 0, sizeof(clsDyn));
    clsDyn.bytes[OFF_CLASS_KIND] = 1u;
    write_ptr(clsDyn.bytes + OFF_CLASS_IMAGE, &dynImg);

    SynthType tDynClass, tDynVal, tDynSzArr;
    make_type(&tDynClass, &clsDyn, MONO_TYPE_CLASS, 0);
    make_type(&tDynVal, &clsDyn, MONO_TYPE_VALUETYPE, 0);
    make_type(&tDynSzArr, &clsDyn, MONO_TYPE_SZARRAY, 0);
    uint32_t hDynClassBefore = odt_domain_type_hash(&tDynClass);
    uint32_t hDynSzArrBefore = odt_domain_type_hash(&tDynSzArr);
    if (hDynClassBefore != odt_domain_type_hash(&tDynVal))
        return 0;

    /* Mutate clsDyn in place from MONO_CLASS_DEF (1) to MONO_CLASS_GTD (2) as reflection_init_generic_class does */
    clsDyn.bytes[OFF_CLASS_KIND] = MONO_CLASS_KIND_GTD;
    write_ptr(clsDyn.bytes + OFF_CLASS_GTD_GCONTAINER, &gtdContainer);
    if (odt_domain_type_hash(&tDynClass) != hDynClassBefore)
        return 0;
    if (odt_domain_type_hash(&tDynVal) != hDynClassBefore)
        return 0;
    if (odt_domain_type_hash(&tDynSzArr) != hDynSzArrBefore)
        return 0;

    /* Dynamic GINST referencing mutated dynamic GTD must also hash identically to GTD */
    SynthGClass dynGclassObj;
    memset(&dynGclassObj, 0, sizeof(dynGclassObj));
    write_ptr(dynGclassObj.bytes + OFF_GCLASS_CONTAINER, &clsDyn);
    write_ptr(dynGclassObj.bytes + OFF_GCLASS_CLASS_INST, &instGinst);

    SynthClass clsDynGinst;
    memset(&clsDynGinst, 0, sizeof(clsDynGinst));
    clsDynGinst.bytes[OFF_CLASS_KIND] = MONO_CLASS_KIND_GINST;
    write_ptr(clsDynGinst.bytes + OFF_CLASS_IMAGE, &dynImg);
    write_ptr(clsDynGinst.bytes + OFF_CLASS_GINST_GCLASS, &dynGclassObj);

    SynthType tDynGinst;
    make_type(&tDynGinst, &clsDynGinst, MONO_TYPE_CLASS, 0);
    if (odt_domain_type_hash(&tDynGinst) != hDynClassBefore)
        return 0;

    /* 5. Multi-dimensional array rank differentiation & PTR recursion */
    SynthClass clsElem;
    memset(&clsElem, 0, sizeof(clsElem));
    clsElem.bytes[OFF_CLASS_KIND] = 1u;
    write_ptr(clsElem.bytes + OFF_CLASS_IMAGE, &staticImg);

    SynthArray arrR2, arrR3;
    memset(&arrR2, 0, sizeof(arrR2));
    memset(&arrR3, 0, sizeof(arrR3));
    write_ptr(arrR2.bytes + OFF_ARRAY_EKLASS, &clsElem);
    arrR2.bytes[OFF_ARRAY_RANK] = 2;
    write_ptr(arrR3.bytes + OFF_ARRAY_EKLASS, &clsElem);
    arrR3.bytes[OFF_ARRAY_RANK] = 3;

    SynthType tMd2, tMd3, tPtrA, tPtrB;
    make_type(&tMd2, &arrR2, MONO_TYPE_ARRAY, 0);
    make_type(&tMd3, &arrR3, MONO_TYPE_ARRAY, 0);
    if (odt_domain_type_hash(&tMd2) == odt_domain_type_hash(&tMd3))
        return 0;

    make_type(&tPtrA, &tVarA1, MONO_TYPE_PTR, 0);
    make_type(&tPtrB, &tVarA2, MONO_TYPE_PTR, 0);
    if (odt_domain_type_hash(&tPtrA) != odt_domain_type_hash(&tPtrB))
        return 0;

    /* 6. Cyclic pointer graph terminates cleanly via HASH_MAX_DEPTH */
    SynthType tCycle;
    make_type(&tCycle, &tCycle, MONO_TYPE_PTR, 0);
    (void)odt_domain_type_hash(&tCycle);

    /* 7. Collision stress test: 10,000 generic params across 2,500 containers in prime table (size 15013) */
    enum { N_KEYS = 10000, TABLE_SZ = 15013 };
#ifdef _WIN32
    HANDLE heap = GetProcessHeap();
    uint8_t *occ = (uint8_t *)HeapAlloc(heap, HEAP_ZERO_MEMORY, TABLE_SZ);
    if (occ == NULL)
        return 0;
#else
    static uint8_t occ[TABLE_SZ];
    memset(occ, 0, sizeof(occ));
#endif

    uint32_t max_probe = 0u;
    SynthGParam gp;
    SynthType ty;
    for (uint32_t i = 0; i < N_KEYS; i++)
    {
        memset(&gp, 0, sizeof(gp));
        /* Simulate 2,500 distinct generic containers at 48-byte aligned heap addresses, 4 params each */
        uintptr_t fake_owner = 0x0000020000000000ULL + ((uint64_t)(i / 4u) * 48ULL);
        write_ptr(gp.bytes + OFF_GPARAM_OWNER, (const void *)fake_owner);
        write_u16(gp.bytes + OFF_GPARAM_NUM, (uint16_t)(i & 3u));
        make_type(&ty, &gp, (i & 1u) ? MONO_TYPE_VAR : MONO_TYPE_MVAR, 0);

        uint32_t slot = odt_domain_type_hash(&ty) % TABLE_SZ;
        uint32_t dist = 0u;
        while (occ[slot] != 0)
        {
            slot++;
            if (slot == TABLE_SZ) slot = 0;
            dist++;
        }
        occ[slot] = 1;
        if (dist > max_probe)
            max_probe = dist;
    }

#ifdef _WIN32
    HeapFree(heap, 0, occ);
#endif

    /* Expected max probe at load 0.666 with uniform hashing is ~15-35; vanilla was ~10,000! */
    if (max_probe > 128u)
        return 0;

    return 1;
}
